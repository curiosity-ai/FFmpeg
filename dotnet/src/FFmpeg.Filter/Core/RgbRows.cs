// Row access shared by the colour filters of libavfilter (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Where the R, G, B and A samples of a packed or planar format are.</summary>
internal readonly struct RgbLayout
{
    private readonly int[] _plane, _offset;
    public readonly int Step, Count;

    public RgbLayout(PixFmtDescriptor d)
    {
        _plane = new int[4];
        _offset = new int[4];
        Count = d.NbComponents;
        int size = d.Comp[0].Depth > 8 ? d.Comp[0].Depth > 16 ? 4 : 2 : 1;
        for (int i = 0; i < Count; i++) (_plane[i], _offset[i], Step) = (d.Comp[i].Plane, d.Comp[i].Offset / size, d.Comp[i].Step / size);
        SampleSize = size;
    }

    public readonly int SampleSize;

    /// <summary>The samples of component c in row y; the next pixel is <see cref="Step"/> samples further.</summary>
    public Span<byte> Row(Frame f, int c, int y) => f.Row(_plane[c], y, f.Width * Step * SampleSize)[(_offset[c] * SampleSize)..];
}

internal static class Floats
{
    public static int Padded(int n) => n + 7 & ~7;

    public static void Load<T>(ReadOnlySpan<byte> s, int step, Span<float> d) where T : struct, IPix
    {
        int x = 0;
        if (step == 1) for (; x <= d.Length - 8; x += 8) Vector256.ConvertToSingle(T.Load8(s, x)).CopyTo(d[x..]);
        else if (step == 4 && T.Size == 1)
            for (; x <= d.Length - 8 && 4 * x + 32 <= s.Length; x += 8) Vector256.ConvertToSingle((Vector256.Create(s.Slice(4 * x, 32)).AsUInt32() & Vector256.Create(255u)).AsInt32()).CopyTo(d[x..]);
        else if (step == 3 && T.Size == 1)
        {
            var pick = Vector128.Create((byte)0, 255, 255, 255, 3, 255, 255, 255, 6, 255, 255, 255, 9, 255, 255, 255);
            for (; x <= d.Length - 8 && 3 * x + 28 <= s.Length; x += 8)
            {
                var r = s.Slice(3 * x, 28);
                var v = Vector256.Create(Vector128.Shuffle(Vector128.Create(r[..16]), pick), Vector128.Shuffle(Vector128.Create(r[12..]), pick));
                Vector256.ConvertToSingle(v.AsInt32()).CopyTo(d[x..]);
            }
        }
        for (; x < d.Length; x++) d[x] = T.Get(s, x * step);
    }

    /// <summary>Truncates and clips to 0..max.</summary>
    public static void Store<T>(ReadOnlySpan<float> s, Span<byte> d, int step, int max) where T : struct, IPix
    {
        int x = 0;
        if (step == 1)
        {
            var (zero, m) = (Vector256<int>.Zero, Vector256.Create(max));
            for (; x <= s.Length - 8; x += 8) T.Store8(d, x, Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Create(s.Slice(x, 8))), zero), m));
        }
        else if (step == 4 && T.Size == 1)
        {
            var (zero, m) = (Vector256<int>.Zero, Vector256.Create(max));
            for (; x <= s.Length - 8 && 4 * x + 32 <= d.Length; x += 8)
            {
                var v = Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Create(s.Slice(x, 8))), zero), m);
                var o = d.Slice(4 * x, 32);
                (Vector256.Create((ReadOnlySpan<byte>)o).AsInt32() & Vector256.Create(~255) | v).AsByte().CopyTo(o);
            }
        }
        else if (step == 3 && T.Size == 1)
        {
            var (zero, m) = (Vector256<int>.Zero, Vector256.Create(max));
            var spread = Vector128.Create((byte)0, 255, 255, 4, 255, 255, 8, 255, 255, 12, 255, 255, 255, 255, 255, 255);
            var keep = Vector128.Create((byte)0, 255, 255, 0, 255, 255, 0, 255, 255, 0, 255, 255, 255, 255, 255, 255);
            for (; x <= s.Length - 8 && 3 * x + 28 <= d.Length; x += 8)
            {
                var v = Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Create(s.Slice(x, 8))), zero), m);
                Span<byte> lo = d.Slice(3 * x, 16), hi = d.Slice(3 * x + 12, 16);
                (Vector128.Create((ReadOnlySpan<byte>)lo) & keep | Vector128.Shuffle(v.GetLower().AsByte(), spread)).CopyTo(lo);
                (Vector128.Create((ReadOnlySpan<byte>)hi) & keep | Vector128.Shuffle(v.GetUpper().AsByte(), spread)).CopyTo(hi);
            }
        }
        for (; x < s.Length; x++) T.Put(d, x * step, Clip(s[x], max));
    }

    /// <summary>C's conversion to int (int.MinValue outside its range) and a clip.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clip(float v, int max) => Math.Clamp(Int(v), 0, max);

    /// <summary>cvttss2si: C#'s cast saturates, x86's gives int.MinValue.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Int(float v) => v is >= -2147483648f and < 2147483648f ? (int)v : int.MinValue;

    public static void LoadF32(ReadOnlySpan<byte> s, Span<float> d)
    {
        int x = 0;
        for (; x <= d.Length - 8; x += 8) Vector256.Create(s.Slice(4 * x, 32)).AsSingle().CopyTo(d[x..]);
        for (; x < d.Length; x++) d[x] = Pix.F32(s, x);
    }

    public static void StoreF32(ReadOnlySpan<float> s, Span<byte> d)
    {
        int x = 0;
        for (; x <= s.Length - 8; x += 8) Vector256.Create(s.Slice(x, 8)).AsByte().CopyTo(d[(4 * x)..]);
        for (; x < s.Length; x++) Pix.F32(d, x, s[x]);
    }
}

/// <summary>A filter that works on rows of R, G, B (and A) samples as floats, in place, for packed and planar formats of any depth.</summary>
public abstract class RgbFilter : VideoFilter
{
    private RgbLayout _layout;
    private readonly float[][] _row = new float[4][];
    private protected int Max;
    /// <summary>A is loaded and stored as well.</summary>
    private protected virtual bool WithAlpha => false;

    protected internal override void ConfigureInput(Link l)
    {
        _layout = new(l.Desc);
        for (int i = 0; i < 4; i++) _row[i] = new float[Floats.Padded(l.Width)];
        Max = Depth == 32 ? 1 : (1 << Depth) - 1;
    }

    private protected ref readonly RgbLayout Layout => ref _layout;

    /// <summary>Reads the options; false when the picture stays as it is.</summary>
    protected abstract bool Prepare(Frame f);

    /// <summary>Changes one row; the lengths are multiples of 8, with rubbish after the picture.</summary>
    protected abstract void Row(Span<float> r, Span<float> g, Span<float> b, Span<float> a);

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Prepare(f))
        {
            Send(0, f);
            return;
        }
        var o = f;
        if (_layout.Step == 1 && !Writable(f))
        {
            // planes: straight into a new frame, without a copy
            o = NewLike(f);
            if (f.PlaneCount > 3 && !WithAlpha) CopyPlane(o, 3, f, 3, f.Width * In.Desc.Comp[3].Step, f.Height);
        }
        else MakeWritable(f);
        if (Depth == 32) Process<U16>(f, o, true);
        else if (Depth > 8) Process<U16>(f, o, false);
        else Process<U8>(f, o, false);
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    internal static bool Writable(Frame f)
    {
        foreach (ref var p in f.Planes) if (!p.Buffer!.IsWritable) return false;
        return true;
    }

    private void Process<T>(Frame f, Frame o, bool f32) where T : struct, IPix
    {
        int n = WithAlpha ? _layout.Count : 3, w = f.Width;
        for (int y = 0; y < f.Height; y++)
        {
            for (int c = 0; c < n; c++)
                if (f32) Floats.LoadF32(_layout.Row(f, c, y), _row[c].AsSpan(0, w));
                else Floats.Load<T>(_layout.Row(f, c, y), _layout.Step, _row[c].AsSpan(0, w));
            Row(_row[0], _row[1], _row[2], _row[3]);
            for (int c = 0; c < n; c++)
                if (f32) Floats.StoreF32(_row[c].AsSpan(0, w), _layout.Row(o, c, y));
                else Floats.Store<T>(_row[c].AsSpan(0, w), _layout.Row(o, c, y), _layout.Step, Max);
        }
    }

    private protected static Vector256<float> Lerp(Vector256<float> a, Vector256<float> b, Vector256<float> f) => a + (b - a) * f;
    private protected static float Lerp(float a, float b, float f) => a + (b - a) * f;
    private protected static Vector256<float> Max3(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Vector256.Max(Vector256.Max(a, b), c);
    private protected static Vector256<float> Min3(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Vector256.Min(Vector256.Min(a, b), c);
    private protected static Vector256<float> Clamp(Vector256<float> v, float lo, float hi) => Vector256.Min(Vector256.Max(v, Vector256.Create(lo)), Vector256.Create(hi));

    /// <summary>preserve_color of preserve_color.h: the lightness of the input and of the output.</summary>
    private protected static (float In, float Out) Lightness(int mode, float ir, float ig, float ib, float r, float g, float b, float max) => (Lightness(mode, ir, ig, ib, max), Lightness(mode, r, g, b, max));

    private static float Lightness(int mode, float r, float g, float b, float max)
    {
        switch (mode)
        {
            case 1: return Math.Max(Math.Max(r, g), b) + Math.Min(Math.Min(r, g), b);
            case 2: return Math.Max(Math.Max(r, g), b);
            case 3: return (r + g + b + 1f) / 3f;
            case 4: return r + g + b;
            case 5: r /= max; g /= max; b /= max; return MathF.Sqrt(r * r + g * g + b * b);
            case 6: r /= max; g /= max; b /= max; return MathF.Cbrt(r * r * r + g * g * g + b * b * b);
            default: return 0;
        }
    }
}
