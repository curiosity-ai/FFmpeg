// Port of libavfilter/vf_vectorscope.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterScopes()
    {
        Add("vectorscope", static () => new VectorscopeFilter());
        Add("waveform", static () => new WaveformFilter());
        Add("ciescope", static () => new CieScopeFilter());
        Add("datascope", static () => new DataScopeFilter());
        Add("pixscope", static () => new PixScopeFilter());
        Add("oscilloscope", static () => new OscilloscopeFilter());
        RegisterSpectra();
    }

    static partial void RegisterSpectra();
}

/// <summary>Common to the scopes: whole planes, and text of 8x8 glyphs over them.</summary>
public abstract class VideoScopeFilter : VideoFilter
{
    /// <summary>The samples of a plane from its first row on, and the distance of its rows in samples.</summary>
    private protected static Span<byte> Whole(Frame f, int plane) => f.Planes[plane].Buffer!.Span[f.Planes[plane].Offset..];
    private protected static int StrideOf<T>(Frame f, int plane) where T : struct, IPix => f.Planes[plane].Stride / T.Size;

    /// <summary>Blends v into the sample, or its difference to the sample if inverting.</summary>
    private protected static void Blend<T>(Span<byte> s, int i, float o1, float o2, int v, bool invert) where T : struct, IPix
    {
        int d = T.Get(s, i);
        T.Put(s, i, (int)(d * o2 + (invert ? v - d : v) * o1));
    }

    private protected static bool Uniform(ValueSet<int>? set, out bool rgb, out int bits, bool all = true)
    {
        (rgb, bits) = (false, 0);
        if (set?.Items is not { Count: > 0 } l) return false;
        static (bool, int) Key(int f) { var d = PixelFormats.Get((PixelFormat)f); return (d.Has(PixFmtFlags.Rgb), d.Comp[0].Depth); }
        var k = Key(l[0]);
        (rgb, bits) = k;
        return !all || l.TrueForAll(x => Key(x) == k);
    }
}

public sealed class VectorscopeFilter : VideoScopeFilter
{
    private int _mode, _x, _y, _pd, _size, _tmin, _tmax, _intensity, _envelope, _tint0, _tint1;
    private readonly int[] _bg = new int[4];
    private float _ftint0, _ftint1;
    private bool _yuv;
    private byte[] _peak = [];

    protected internal override int[]? KnownInputFormats => List(Options.I("x") + Options.I("y") == 3 && Options.I("x") is 1 or 2 ? "vectorscope.in2_pix_fmts" : "vectorscope.in1_pix_fmts");
    protected internal override bool FormatsReady => Uniform(In.Out.Formats, out _, out int bits) && bits is 8 or 9 or 10 or 12;

    protected internal override void QueryFormats()
    {
        (_x, _y) = (Options.I("x"), Options.I("y"));
        Uniform(In.Out.Formats, out bool rgb, out int bits);
        Out.Out.Formats = ValueSet<int>.Of(List($"vectorscope.out_{(rgb ? "rgb" : "yuv")}{bits}_pix_fmts"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        (_mode, _yuv, _size) = (Options.I("mode"), !l.Desc.Has(PixFmtFlags.Rgb), 1 << l.Desc.Comp[0].Depth);
        (_tmin, _tmax) = ((int)(Options.F("lthreshold") * (_size - 1)), (int)(Options.F("hthreshold") * (_size - 1)));
        if (_tmin > _tmax) throw Invalid("low threshold should be less than high threshold");
        _pd = _mode == 0 && _yuv || _x == _y ? 0 : 3 - _x - _y;
        _bg[1] = _bg[2] = _yuv ? _size / 2 : 0;
        _peak = new byte[_size * _size];
    }

    protected internal override void ConfigureOutput(Link o) => (o.Width, o.Height, o.Sar) = (_size, _size, new(1, 1));

    protected override void OnFrame(int pad, Frame f)
    {
        _bg[3] = (int)(Options.F("bgopacity") * (_size - 1));
        (_ftint0, _ftint1) = (Options.F("tint0"), Options.F("tint1"));
        (_tint0, _tint1) = ((int)(.5f * (_ftint0 + 1f) * (_size - 1)), (int)(.5f * (_ftint1 + 1f) * (_size - 1)));
        _intensity = (int)(Options.F("intensity") * (_size - 1));
        _envelope = Options.I("envelope");
        var o = NewVideo(Out);
        o.CopyProps(f);
        o.SampleAspectRatio = Out.Sar;
        if (_size == 256) Scope<U8>(f, o);
        else Scope<U16>(f, o);
        if (_yuv && Options.I("graticule") > 0)
        {
            int cs = Options.I("colorspace");
            bool hd = cs != 0 ? cs == 2 : f.ColorSpace is not (5 or 6);
            if (_size == 256) Graticule<U8>(o, hd);
            else Graticule<U16>(o, hd);
        }
        for (int p = 0; p < o.PlaneCount; p++)
        {
            ref var pl = ref o.Planes[p];
            pl.Offset += (_size - 1) * pl.Stride;
            pl.Stride = -pl.Stride;
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Scope<T>(Frame f, Frame o) where T : struct, IPix
    {
        int max = _size - 1, mid = _size / 2, n = _size, tmin = _tmin, tmax = _tmax, add = _intensity;
        for (int p = 0; p < o.PlaneCount; p++)
            for (int y = 0; y < n; y++) Pix.Fill(o.Row(p, y, n * T.Size), _mode is 1 or 5 && p == _pd ? 0 : _bg[p], T.Size == 2);
        Span<byte> dx = Whole(o, _x), dy = Whole(o, _y), dd = Whole(o, _pd);
        int stride = StrideOf<T>(o, 0), w = PlaneW(_x), h = PlaneH(_y), hsub = 0, vsub = 0;
        if (_mode == 4) (w, h, hsub, vsub) = (f.Width, f.Height, In.Desc.Log2ChromaW, In.Desc.Log2ChromaH);
        for (int i = 0; i < h; i++)
        {
            ReadOnlySpan<byte> sx = f.Row(_x, i >> vsub, ((w - 1 >> hsub) + 1) * T.Size), sy = f.Row(_y, i >> vsub, ((w - 1 >> hsub) + 1) * T.Size), sd = f.Row(_pd, i, w * T.Size);
            if (_mode is 0 or 1 or 5)
            {
                Accumulate<T>(sx, sy, sd, dd, w, stride);
                continue;
            }
            if (_mode == 2) Points<T, Color2>(sx, sy, sd, dx, dy, dd, w, stride, hsub);
            else if (_mode == 4) Points<T, Color4>(sx, sy, sd, dx, dy, dd, w, stride, hsub);
            else Points<T, Color3>(sx, sy, sd, dx, dy, dd, w, stride, hsub);
        }
        if (_envelope != 0) Envelope<T>(Whole(o, _mode == 1 || !_yuv ? _pd : 0), stride);
        for (int i = 0; i < n; i++)
        {
            int at = i * stride;
            if (o.PlaneCount > 3)
            {
                var a = o.Row(3, i, n * T.Size);
                for (int j = 0; j < n; j++) if (T.Get(dd, at + j) != 0) T.Put(a, j, max);
            }
            if (_mode == 0 && _yuv)
            {
                if (_tint0 == mid && _tint1 == mid) continue;
                Span<byte> u = o.Row(1, i, n * T.Size), v = o.Row(2, i, n * T.Size);
                for (int j = 0; j < n; j++)
                    if (T.Get(dd, at + j) != 0)
                    {
                        T.Put(u, j, _tint0);
                        T.Put(v, j, _tint1);
                    }
            }
            else if (_mode == 0)
            {
                for (int j = 0; j < n; j++)
                    if (T.Get(dd, at + j) != 0)
                    {
                        T.Put(dx, at + j, Math.Clamp((int)(T.Get(dd, at + j) + T.Get(dd, at + j) * _ftint0), 0, max));
                        T.Put(dy, at + j, Math.Clamp((int)(T.Get(dd, at + j) + T.Get(dd, at + j) * _ftint1), 0, max));
                    }
            }
            else if (_mode is 1 or 5)
                for (int j = 0; j < n; j++)
                    if (T.Get(dd, at + j) == 0)
                    {
                        T.Put(dx, at + j, j);
                        T.Put(dy, at + j, i);
                        T.Put(dd, at + j, _mode == 1 ? mid : (int)(mid * 1.41421356237309504880 - Math.Sqrt((double)(i - mid) * (i - mid) + (double)(j - mid) * (j - mid))));
                    }
        }
    }

    private interface IMode;
    private readonly struct Color2 : IMode;
    private readonly struct Color3 : IMode;
    private readonly struct Color4 : IMode;

    /// <summary>A row of the modes that also store the colours.</summary>
    private void Points<T, TMode>(ReadOnlySpan<byte> sx, ReadOnlySpan<byte> sy, ReadOnlySpan<byte> sd, Span<byte> dx, Span<byte> dy, Span<byte> dd, int w, int stride, int hsub) where T : struct, IPix where TMode : struct, IMode
    {
        int max = _size - 1, mid = _size / 2, tmin = _tmin, tmax = _tmax, add = _intensity;
        bool yuv = _yuv;
        if (typeof(TMode) != typeof(Color4)) hsub = 0;
        if (T.Size == 1 && stride >= 256)
        {
            // one check for the three planes: every position is below 255 * stride + 256
            int size = 255 * stride + 256;
            dx = dx[..size];
            dy = dy[..size];
            dd = dd[..size];
            Bytes<TMode>(sx, sy, sd[..w], dx, dy, dd, stride, hsub);
            return;
        }
        for (int j = 0; j < w; j++)
        {
            int x = T.Get(sx, j >> hsub), y = T.Get(sy, j >> hsub), z = T.Get(sd, j);
            if (T.Size != 1) (x, y) = (Math.Min(x, max), Math.Min(y, max));
            if (z < tmin || z > tmax) continue;
            int pos = y * stride + x, d = T.Get(dd, pos);
            if (typeof(TMode) == typeof(Color2))
            {
                if (d == 0) T.Put(dd, pos, yuv ? Math.Abs(mid - x) + Math.Abs(mid - y) : Math.Min(x + y, max));
            }
            else if (typeof(TMode) == typeof(Color4)) T.Put(dd, pos, z + (d - z & ~(d - z >> 31))); // the larger one
            else T.Put(dd, pos, max + (d + add - max & d + add - max >> 31)); // the smaller one; no branches, they are unpredictable
            T.Put(dx, pos, x);
            T.Put(dy, pos, y);
        }
    }

    /// <summary><see cref="Points"/> for bytes; the planes have the same length.</summary>
    private void Bytes<TMode>(ReadOnlySpan<byte> sx, ReadOnlySpan<byte> sy, ReadOnlySpan<byte> sd, Span<byte> dx, Span<byte> dy, Span<byte> dd, int stride, int hsub) where TMode : struct, IMode
    {
        int tmin = _tmin, range = _tmax - _tmin, add = _intensity, run = 1 << hsub;
        bool yuv = _yuv;
        sy = sy[..sx.Length];
        dy = dy[..dx.Length];
        dd = dd[..dx.Length];
        if (hsub == 0)
        {
            sd = sd[..sx.Length];
            for (int i = 0; i < sx.Length; i++) Point(sx[i], sy[i], sd[i], dx, dy, dd);
            return;
        }
        for (int i = 0; i < sx.Length; i++)
            for (int j = i << hsub, end = Math.Min(j + run, sd.Length); j < end; j++) Point(sx[i], sy[i], sd[j], dx, dy, dd);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Point(byte x, byte y, int z, Span<byte> dx, Span<byte> dy, Span<byte> dd)
        {
            int pos = y * stride + x;
            if ((uint)(z - tmin) > (uint)range || (uint)pos >= (uint)dd.Length) return;
            int d = dd[pos];
            // no branches where they are unpredictable
            if (typeof(TMode) == typeof(Color2)) d = d != 0 ? d : yuv ? Math.Abs(128 - x) + Math.Abs(128 - y) : Math.Min(x + y, 255);
            else if (typeof(TMode) == typeof(Color4)) d = z + (d - z & ~(d - z >> 31));
            else d = d + add | 255 - (d + add) >> 31;
            // in this order, because the planes can be the same
            dd[pos] = (byte)d;
            dx[pos] = x;
            dy[pos] = y;
        }
    }

    /// <summary>A row of the modes that only count the points; no subsampling here.</summary>
    private void Accumulate<T>(ReadOnlySpan<byte> sx, ReadOnlySpan<byte> sy, ReadOnlySpan<byte> sd, Span<byte> dd, int w, int stride) where T : struct, IPix
    {
        int max = _size - 1, add = _intensity, tmin = _tmin, tmax = _tmax;
        if (T.Size == 1)
        {
            sx = sx[..w];
            sy = sy[..w];
            if (tmin == 0 && tmax == max)
            {
                for (int j = 0; j < sx.Length; j++)
                {
                    ref byte d = ref dd[sy[j] * stride + sx[j]];
                    int v = d + add;
                    d = (byte)(v | 255 - v >> 31); // no branch: unpredictable where the counts saturate
                }
                return;
            }
            sd = sd[..w];
            for (int j = 0; j < sx.Length; j++)
            {
                if (sd[j] < tmin || sd[j] > tmax) continue;
                ref byte d = ref dd[sy[j] * stride + sx[j]];
                int v = d + add;
                d = (byte)(v | 255 - v >> 31);
            }
            return;
        }
        for (int j = 0; j < w; j++)
        {
            int x = Math.Min(T.Get(sx, j), max), y = Math.Min(T.Get(sy, j), max), z = T.Get(sd, j), pos = y * stride + x;
            if (z < tmin || z > tmax) continue;
            T.Put(dd, pos, Math.Min(T.Get(dd, pos) + add, max));
        }
    }

    private void Envelope<T>(Span<byte> d, int stride) where T : struct, IPix
    {
        int n = _size, max = n - 1;
        if (_envelope > 1)
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++) if (T.Get(d, i * stride + j) != 0) _peak[i * n + j] = 1;
        // in place, so the points already raised count as set, which they were
        if (_envelope != 2)
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    int p = i * stride + j;
                    if (T.Get(d, p) != 0 && (j == 0 || T.Get(d, p - 1) == 0 || j == max || T.Get(d, p + 1) == 0 || i == 0 || T.Get(d, p - stride) == 0 || i == max || T.Get(d, p + stride) == 0)) T.Put(d, p, max);
                }
        if (_envelope > 1)
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    int p = i * n + j;
                    if (_peak[p] != 0 && (j == 0 || _peak[p - 1] == 0 || j == max || _peak[p + 1] == 0 || i == 0 || _peak[p - n] == 0 || i == max || _peak[p + n] == 0)) T.Put(d, i * stride + j, max);
                }
    }

    private static ReadOnlySpan<byte> Positions601 =>
    [
        81, 90, 240, 41, 240, 110, 170, 166, 16, 210, 16, 146, 145, 54, 34, 106, 202, 222, 162, 44, 142, 131, 156, 44, 112, 72, 58, 84, 184, 198, 65, 100, 212, 35, 212, 114, 235, 128, 128, 16, 128, 128,
    ];

    private static ReadOnlySpan<byte> Positions709 =>
    [
        63, 102, 240, 32, 240, 118, 188, 154, 16, 219, 16, 138, 173, 42, 26, 78, 214, 230, 28, 212, 120, 51, 109, 212, 63, 193, 204, 133, 63, 52, 145, 147, 44, 168, 44, 136, 235, 128, 128, 16, 128, 128,
    ];

    private static readonly string[] s_names = ["R", "B", "Cy", "Yl", "G", "Mg"];

    private void Graticule<T>(Frame o, bool hd) where T : struct, IPix
    {
        int max = _size - 1, m = _size / 256, kind = Options.I("graticule"), flags = Options.I("flags");
        float op = Options.F("opacity"), f = (float)(1.0 - op);
        var pos = hd ? Positions709 : Positions601;
        Span<int> color = stackalloc int[4];
        for (int i = 0; i < 14; i++)
        {
            if (i >= 12 && (flags & 1 << i - 12) == 0) continue;
            int x = pos[3 * i + _x] * m, y = pos[3 * i + _y] * m, d = pos[3 * i + _pd] * m;
            if (i == 13 && kind == 2 && _size == 256) d = pos[3 * 12 + _pd]; // C takes the value of white
            if (kind == 1) (color[0], color[1], color[2]) = (128 * m, 0, 0);
            else if (kind == 2)
            {
                color[_pd] = d;
                color[_x] = x;
                color[_y] = y;
            }
            else color.Fill(max);
            color[3] = max;
            for (int p = 0; p < o.PlaneCount; p++)
                Dots<T>(Whole(o, p), StrideOf<T>(o, p), x, y, color[p], op, f, kind == 3 && (p < 3 || _size == 256));
        }
        for (int i = 0; i < 6 && (flags & 4) != 0; i++)
        {
            int x = pos[3 * i + _x] * m, y = pos[3 * i + _y] * m, d = pos[3 * i + _pd] * m, half = _size == 256 ? 128 : max / 2;
            color.Clear();
            if (kind == 1) color[0] = 128 * m;
            else if (kind == 2)
            {
                color[_pd] = d;
                color[_x] = x;
                color[_y] = y;
            }
            else color.Fill(max);
            color[3] = max;
            x = Math.Clamp(x > half ? x + 8 : x - 14, 0, o.Width - 9);
            y = Math.Clamp(y > half ? y + 8 : y - 14, 0, o.Height - 9);
            for (int p = 0; p < o.PlaneCount; p++)
            {
                var s = Whole(o, p);
                int stride = StrideOf<T>(o, p);
                for (int k = 0; k < s_names[i].Length; k++)
                    for (int r = 0; r < 8; r++)
                        for (int b = 0; b < 8; b++)
                            if ((VgaFont.Cga[s_names[i][k] * 8 + 7 - r] & 0x80 >> b) != 0) Blend<T>(s, (y + r) * stride + x + k * 8 + b, op, f, color[p], kind == 3);
            }
        }
    }

    private static void Dots<T>(Span<byte> s, int stride, int x, int y, int v, float o, float f, bool invert) where T : struct, IPix
    {
        int c = y * stride + x;
        for (int r = -3; r <= 3; r++)
        {
            if (r is > -2 and < 2) continue;
            for (int k = -3; k <= 3; k++) if (k is -3 or 3 || r is -3 or 3 && k is -2 or 2) Blend<T>(s, c + r * stride + k, o, f, v, invert);
        }
    }
}
