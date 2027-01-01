// Port of libavfilter/vf_hqdn3d.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class Hqdn3dFilter : VideoFilter
{
    private readonly short[][] _coefs = new short[4][];
    private readonly ushort[]?[] _frames = new ushort[3][];
    private ushort[] _line = [];

    private static readonly string[] s_names = ["luma_spatial", "luma_tmp", "chroma_spatial", "chroma_tmp"];
    private readonly double[] _strength = new double[4];

    protected internal override void Init()
    {
        double ls = Options.D("luma_spatial"), cs = Options.D("chroma_spatial"), lt = Options.D("luma_tmp"), ct = Options.D("chroma_tmp");
        if (ls == 0) ls = 4.0;
        if (cs == 0) cs = 3.0 * ls / 4.0;
        if (lt == 0) lt = 6.0 * ls / 4.0;
        if (ct == 0) ct = lt * cs / ls;
        (_strength[0], _strength[1], _strength[2], _strength[3]) = (ls, lt, cs, ct);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        for (int i = 0; i < 4; i++) _coefs[i] = Coefs(_strength[i]);
        _line = new ushort[In.Width];
    }

    /// <summary>A command sets one strength, also to 0. The others keep the values that were derived at the start.</summary>
    protected override bool OnCommand(string cmd, string arg)
    {
        if (!base.OnCommand(cmd, arg)) return false;
        if (Array.IndexOf(s_names, cmd) is >= 0 and var i) _coefs[i] = Coefs(_strength[i] = Options.D(cmd));
        return true;
    }

    private short[] Coefs(double strength)
    {
        int bits = Depth == 16 ? 8 : 4, n = 256 << bits;
        var t = new short[2 * n];
        double gamma = Math.Log(0.25) / Math.Log(1.0 - Math.Min(strength, 252.0) / 255.0 - 0.00001);
        for (int i = -n; i < n; i++)
        {
            double f = (i * (1 << (9 - bits)) + (1 << (8 - bits)) - 1) / 512.0;
            double simil = Math.Max(0, 1.0 - Math.Abs(f) / 255.0);
            t[n + i] = (short)Round(Math.Pow(simil, gamma) * 256.0 * f);
        }
        t[0] = strength != 0 ? (short)1 : (short)0;
        return t;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Frame o = f;
        if (!Enabled) o = NewLike(f);
        else MakeWritable(f);
        for (int p = 0; p < 3; p++)
            if (Depth == 8) Denoise<U8>(f, o, p);
            else Denoise<U16>(f, o, p);
        if (!Enabled) Graph.Recycle(o);
        Send(0, f);
    }

    private void Denoise<T>(Frame f, Frame o, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, up = 16 - Depth, half = ((1 << up) - 1) >> 1, mask = (1 << Depth) - 1;
        var prev = _frames[p];
        if (prev is null)
        {
            _frames[p] = prev = new ushort[w * h];
            for (int y = 0; y < h; y++)
            {
                var s = f.Row(p, y, n);
                for (int x = 0; x < w; x++) prev[y * w + x] = (ushort)(((T.Get(s, x) & mask) << up) + half);
            }
        }
        short[] spatial = _coefs[p == 0 ? 0 : 2], temporal = _coefs[p == 0 ? 1 : 3];
        for (int y = 0; y < h; y++)
            if (spatial[0] == 0) Temporal<T>(f.Row(p, y, n), o.Row(p, y, n), prev.AsSpan(y * w, w), temporal, up, half, mask);
            else if (y == 0) First<T>(f.Row(p, y, n), o.Row(p, y, n), _line.AsSpan(0, w), prev.AsSpan(0, w), spatial, temporal, up, half, mask);
            else Row<T>(f.Row(p, y, n), o.Row(p, y, n), _line.AsSpan(0, w), prev.AsSpan(y * w, w), spatial, temporal, up, half, mask);
    }

    /// <summary>For a spatial strength of 0, which only a command can set.</summary>
    private static void Temporal<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<ushort> frame, ReadOnlySpan<short> temporal, int up, int half, int mask) where T : struct, IPix
    {
        int mid = temporal.Length / 2, shift = mid == 4096 ? 4 : 0;
        for (int x = 0; x < frame.Length; x++)
        {
            int c = ((T.Get(s, x) & mask) << up) + half, v = c + temporal[mid + ((frame[x] - c) >> shift)];
            frame[x] = (ushort)v;
            T.Put(d, x, v >> up);
        }
    }

    private static void First<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<ushort> line, Span<ushort> frame, ReadOnlySpan<short> spatial, ReadOnlySpan<short> temporal, int up, int half, int mask) where T : struct, IPix
    {
        int mid = spatial.Length / 2, shift = mid == 4096 ? 4 : 0, left = ((T.Get(s, 0) & mask) << up) + half;
        for (int x = 0; x < line.Length; x++)
        {
            int c = ((T.Get(s, x) & mask) << up) + half;
            left = c + spatial[mid + ((left - c) >> shift)];
            line[x] = (ushort)left;
            int v = left + temporal[mid + ((frame[x] - left) >> shift)];
            frame[x] = (ushort)v;
            T.Put(d, x, v >> up);
        }
    }

    private static void Row<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<ushort> line, Span<ushort> frame, ReadOnlySpan<short> spatial, ReadOnlySpan<short> temporal, int up, int half, int mask) where T : struct, IPix
    {
        int w = line.Length, mid = spatial.Length / 2, shift = mid == 4096 ? 4 : 0;
        s = s[..(w * T.Size)];
        d = d[..(w * T.Size)];
        frame = frame[..w];
        int left = ((T.Get(s, 0) & mask) << up) + half;
        for (int x = 0; x < line.Length; x++)
        {
            int t = left + spatial[mid + ((line[x] - left) >> shift)];
            if (x + 1 < w)
            {
                int c = ((T.Get(s, x + 1) & mask) << up) + half;
                left = c + spatial[mid + ((left - c) >> shift)];
            }
            line[x] = (ushort)t;
            t += temporal[mid + ((frame[x] - t) >> shift)];
            frame[x] = (ushort)t;
            T.Put(d, x, t >> up);
        }
    }
}
