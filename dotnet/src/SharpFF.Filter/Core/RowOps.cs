// Row loops for filters that compute each sample from the samples of a few rows (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>One vector of output samples from up to four vectors of input samples.</summary>
internal interface IRowOp<T> where T : unmanaged, INumber<T>
{
    Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d);
}

/// <summary>One vector of output samples from a pixel (e) and its eight neighbours: a b c / d e f / g h i.</summary>
internal interface INeighbourOp<T> where T : unmanaged, INumber<T>
{
    Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> e, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i);
}

internal static class RowOps
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<T> V<T>(ReadOnlySpan<byte> s, int i) where T : unmanaged => Vector256.Create(s.Slice(i, 32)).As<byte, T>();
    /// <summary>|a - b| of unsigned samples or floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<T> AbsDiff<T>(Vector256<T> a, Vector256<T> b) where T : unmanaged => Vector256.Max(a, b) - Vector256.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<T> All<T>(int v) where T : unmanaged, INumber<T> => Vector256.Create(T.CreateTruncating(v));

    /// <summary>Runs an operation over a row; unused inputs may be any row of the same length.</summary>
    public static void Run<T, TOp>(in TOp op, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst) where T : unmanaged, INumber<T> where TOp : struct, IRowOp<T>
    {
        int n = dst.Length, x = 0;
        a = a[..n];
        b = b[..n];
        c = c[..n];
        d = d[..n];
        var o = op;
        for (; x <= n - 32; x += 32) o.Do(V<T>(a, x), V<T>(b, x), V<T>(c, x), V<T>(d, x)).AsByte().CopyTo(dst.Slice(x, 32));
        if (x == n) return;
        Span<byte> t = stackalloc byte[5 * 32];
        t.Clear();
        a[x..].CopyTo(t);
        b[x..].CopyTo(t[32..]);
        c[x..].CopyTo(t[64..]);
        d[x..].CopyTo(t[96..]);
        o.Do(V<T>(t, 0), V<T>(t, 32), V<T>(t, 64), V<T>(t, 96)).AsByte().CopyTo(t[128..]);
        t.Slice(128, n - x).CopyTo(dst[x..]);
    }

    /// <summary>
    /// Runs an operation over a plane. Neighbours outside the plane are the border samples, or with <paramref name="mirrorX"/> and <paramref name="mirrorY"/> the samples one inside the border.
    /// </summary>
    public static void Neighbours<T, TOp>(in TOp op, Frame src, Frame dst, int p, int w, int h, bool mirrorX, bool mirrorY, byte[] scratch) where T : unmanaged, INumber<T> where TOp : struct, INeighbourOp<T>
    {
        int s = SizeOf<T>(), n = w * s, stride = (n + 2 * s + 32 + 31) & ~31;
        if (scratch.Length < 3 * stride + 64) throw new ArgumentException("scratch");
        Span<byte> r0 = scratch.AsSpan(0, stride), r1 = scratch.AsSpan(stride, stride), r2 = scratch.AsSpan(2 * stride, stride);
        int at = mirrorX ? Math.Min(1, w - 1) : 0;
        void Fill(Span<byte> r, int y)
        {
            y = y < 0 ? mirrorY ? Math.Min(1, h - 1) : 0 : y >= h ? mirrorY ? Math.Max(h - 2, 0) : h - 1 : y;
            var row = src.Row(p, y, n);
            row.CopyTo(r[s..]);
            row.Slice(at * s, s).CopyTo(r);
            row.Slice((w - 1 - at) * s, s).CopyTo(r[(n + s)..]);
        }
        Fill(r0, -1);
        Fill(r1, 0);
        Span<byte> last = stackalloc byte[32];
        var o = op;
        for (int y = 0; y < h; y++)
        {
            Fill(r2, y + 1);
            var d = dst.Row(p, y, n);
            int x = 0;
            ReadOnlySpan<byte> a0 = r0, a1 = r1, a2 = r2;
            for (; x <= n - 32; x += 32)
                o.Do(V<T>(a0, x), V<T>(a0, x + s), V<T>(a0, x + 2 * s), V<T>(a1, x), V<T>(a1, x + s), V<T>(a1, x + 2 * s), V<T>(a2, x), V<T>(a2, x + s), V<T>(a2, x + 2 * s)).AsByte().CopyTo(d.Slice(x, 32));
            if (x < n)
            {
                o.Do(V<T>(a0, x), V<T>(a0, x + s), V<T>(a0, x + 2 * s), V<T>(a1, x), V<T>(a1, x + s), V<T>(a1, x + 2 * s), V<T>(a2, x), V<T>(a2, x + s), V<T>(a2, x + 2 * s)).AsByte().CopyTo(last);
                last[..(n - x)].CopyTo(d[x..]);
            }
            var r = r0;
            r0 = r1;
            r1 = r2;
            r2 = r;
        }
    }

    /// <summary>Scratch size for <see cref="Neighbours"/>.</summary>
    public static int NeighbourScratch(int widthBytes) => 3 * ((widthBytes + 128) & ~31) + 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int SizeOf<T>() => typeof(T) == typeof(byte) ? 1 : typeof(T) == typeof(ushort) ? 2 : 4;
}

/// <summary>Filters that combine frames of the same size from several inputs row by row; output properties come from the first input.</summary>
public abstract class RowSyncFilter : SyncFilter
{
    protected int PlaneMask = 15;
    protected bool Wide, Float;
    protected int Max;
    /// <summary>The input whose planes are copied when they are not selected.</summary>
    protected virtual int CopyFrom => 0;

    protected virtual SyncExtend After => SyncExtend.Infinity;

    protected internal override void ConfigureOutput(Link o)
    {
        for (int i = 1; i < Inputs.Length; i++)
            if (Inputs[i]!.Width != In.Width || Inputs[i]!.Height != In.Height) throw Invalid($"Input link sizes do not match ({In.Width}x{In.Height} vs {Inputs[i]!.Width}x{Inputs[i]!.Height}).");
        Wide = Depth > 8;
        Float = Depth == 32;
        Max = Float ? 1 : (1 << Depth) - 1;
        ConfigureAll(SyncExtend.Stop, After);
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
        Ready();
    }

    protected virtual void Ready() { }

    protected override void OnEvent()
    {
        var m = Sync.Peek(0)!;
        Frame o;
        if (!Enabled) o = Clone(m);
        else
        {
            o = NewLike(m);
            for (int p = 0; p < Out.Desc.PlaneCount; p++)
            {
                int n = PlaneW(p) * Out.Desc.Comp[0].Step, h = PlaneH(p);
                if ((PlaneMask >> p & 1) == 0) CopyPlane(o, p, Sync.Peek(CopyFrom)!, p, n, h);
                else
                    for (int y = 0; y < h; y++)
                        Row(p, m.Row(p, y, n), Sync.Peek(1)!.Row(p, y, n), Inputs.Length > 2 ? Sync.Peek(2)!.Row(p, y, n) : default, Inputs.Length > 3 ? Sync.Peek(3)!.Row(p, y, n) : default, o.Row(p, y, n));
            }
        }
        o.Pts = SyncPts;
        Send(0, o);
    }

    protected abstract void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst);
}
