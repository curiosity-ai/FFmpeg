// Row access shared by the colour filters of libavfilter (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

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

    /// <summary>All components are bytes of 3 or 4 byte pixels.</summary>
    public bool IsPackedBytes => SampleSize == 1 && Step is 3 or 4;

    /// <summary>All components are 16-bit words of pixels with 3 or 4 of them.</summary>
    public bool IsPackedWords => SampleSize == 2 && Step is 3 or 4;

    public int Offset(int c) => _offset[c];

    /// <summary>The samples of component c in row y; the next pixel is <see cref="Step"/> samples further.</summary>
    public Span<byte> Row(Frame f, int c, int y) => f.Row(_plane[c], y, f.Width * Step * SampleSize)[(_offset[c] * SampleSize)..];
}

/// <summary>Eight packed pixels of 3 or 4 bytes as 32-bit integers.</summary>
internal static class PackedRgb
{
    /// <summary>The number of bytes a load or store at a pixel needs.</summary>
    public static int Need(int step) => step == 3 ? 28 : 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Load(ReadOnlySpan<byte> row, int x, int step)
    {
        if (step == 4) return Vector256.Create(row.Slice(4 * x, 32)).AsInt32();
        var pick = Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255);
        var r = row.Slice(3 * x, 28);
        return Vector256.Create(Vector128.Shuffle(Vector128.Create(r[..16]), pick), Vector128.Shuffle(Vector128.Create(r[12..]), pick)).AsInt32();
    }

    /// <summary>Four bytes after the pixels are overwritten when the step is 3: go from left to right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<byte> row, int x, int step, Vector256<int> v)
    {
        if (step == 4)
        {
            v.AsByte().CopyTo(row.Slice(4 * x, 32));
            return;
        }
        var pick = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
        var d = row.Slice(3 * x, 28);
        Vector128.Shuffle(v.GetLower().AsByte(), pick).CopyTo(d);
        Vector128.Shuffle(v.GetUpper().AsByte(), pick).CopyTo(d[12..]);
    }
}

/// <summary>Four packed pixels of 3 or 4 words as 64-bit integers.</summary>
internal static class PackedWords
{
    /// <summary>The number of bytes that two loads or stores in a row need.</summary>
    public static int Need(int step) => step == 3 ? 52 : 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ulong> Load(ReadOnlySpan<byte> row, int x, int step)
    {
        if (step == 4) return Vector256.Create(row.Slice(8 * x, 32)).AsUInt64();
        var pick = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 255, 255, 6, 7, 8, 9, 10, 11, 255, 255);
        var r = row.Slice(6 * x, 28);
        return Vector256.Create(Vector128.Shuffle(Vector128.Create(r[..16]), pick), Vector128.Shuffle(Vector128.Create(r[12..]), pick)).AsUInt64();
    }

    /// <summary>Four bytes after the pixels are overwritten when the step is 3: go from left to right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<byte> row, int x, int step, Vector256<ulong> v)
    {
        if (step == 4)
        {
            v.AsByte().CopyTo(row.Slice(8 * x, 32));
            return;
        }
        var pick = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 255, 255, 255, 255);
        var d = row.Slice(6 * x, 28);
        Vector128.Shuffle(v.GetLower().AsByte(), pick).CopyTo(d);
        Vector128.Shuffle(v.GetUpper().AsByte(), pick).CopyTo(d[12..]);
    }

    /// <summary>One component of eight pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Component(Vector256<ulong> lo, Vector256<ulong> hi, int offset)
    {
        var low = Vector256.Create(0xffffUL);
        return Vector256.ConvertToSingle(Vector256.Narrow(lo >>> 16 * offset & low, hi >>> 16 * offset & low).AsInt32());
    }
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
        if (!Writable(f))
        {
            // straight into a new frame, without a copy
            o = NewLike(f);
            if (_layout.Step == 1 && f.PlaneCount > 3 && !WithAlpha) CopyPlane(o, 3, f, 3, f.Width * In.Desc.Comp[3].Step, f.Height);
        }
        if (Depth == 32) Process<U16>(f, o, true);
        else if (_layout.IsPackedWords) ProcessWords(f, o);
        else if (Depth > 8) Process<U16>(f, o, false);
        else if (_layout.IsPackedBytes) ProcessPacked(f, o);
        else Process<U8>(f, o, false);
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    internal static bool Writable(Frame f)
    {
        foreach (ref var p in f.Planes) if (!p.Buffer!.IsWritable) return false;
        return true;
    }

    /// <summary>Packed bytes: all components of a pixel at once, from f to o, which can be the same.</summary>
    private void ProcessPacked(Frame f, Frame o)
    {
        int step = _layout.Step, w = f.Width, need = PackedRgb.Need(step);
        bool alpha = WithAlpha && _layout.Count == 4;
        int sr = 8 * _layout.Offset(0), sg = 8 * _layout.Offset(1), sb = 8 * _layout.Offset(2), sa = step == 3 ? 24 : 48 - sr - sg - sb;
        int keep = alpha || step == 3 ? 0 : 255 << sa;
        var low = Vector256.Create(255);
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> row = f.Row(0, y, w * step);
            var to = o.Row(0, y, w * step);
            Span<float> r = _row[0].AsSpan(0, w), g = _row[1].AsSpan(0, w), b = _row[2].AsSpan(0, w), a = _row[3].AsSpan(0, w);
            int x = 0;
            for (; x <= w - 8 && x * step + need <= row.Length; x += 8)
            {
                var v = PackedRgb.Load(row, x, step);
                Vector256.ConvertToSingle(v >>> sr & low).CopyTo(r.Slice(x, 8));
                Vector256.ConvertToSingle(v >>> sg & low).CopyTo(g.Slice(x, 8));
                Vector256.ConvertToSingle(v >>> sb & low).CopyTo(b.Slice(x, 8));
                if (alpha) Vector256.ConvertToSingle(v >>> sa & low).CopyTo(a.Slice(x, 8));
            }
            for (; x < w; x++)
            {
                var p = row.Slice(x * step, step);
                (r[x], g[x], b[x]) = (p[sr >> 3], p[sg >> 3], p[sb >> 3]);
                if (alpha) a[x] = p[sa >> 3];
            }
            Row(_row[0], _row[1], _row[2], _row[3]);
            for (x = 0; x <= w - 8 && x * step + need <= row.Length; x += 8)
            {
                var v = Bytes8(r, x) << sr | Bytes8(g, x) << sg | Bytes8(b, x) << sb;
                if (alpha) v |= Bytes8(a, x) << sa;
                else if (keep != 0) v |= PackedRgb.Load(row, x, step) & Vector256.Create(keep);
                PackedRgb.Store(to, x, step, v);
            }
            for (; x < w; x++)
            {
                var p = to.Slice(x * step, step);
                if (keep != 0) row.Slice(x * step, step).CopyTo(p);
                (p[sr >> 3], p[sg >> 3], p[sb >> 3]) = ((byte)Floats.Clip(r[x], 255), (byte)Floats.Clip(g[x], 255), (byte)Floats.Clip(b[x], 255));
                if (alpha) p[sa >> 3] = (byte)Floats.Clip(a[x], 255);
            }
        }
    }

    /// <summary>The same for words.</summary>
    private void ProcessWords(Frame f, Frame o)
    {
        int step = _layout.Step, w = f.Width, bytes = 2 * step, need = PackedWords.Need(step);
        bool alpha = WithAlpha && _layout.Count == 4;
        int or = _layout.Offset(0), og = _layout.Offset(1), ob = _layout.Offset(2), oa = step == 3 ? 3 : 6 - or - og - ob;
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> row = f.Row(0, y, w * bytes);
            var to = o.Row(0, y, w * bytes);
            Span<float> r = _row[0].AsSpan(0, w), g = _row[1].AsSpan(0, w), b = _row[2].AsSpan(0, w), a = _row[3].AsSpan(0, w);
            int x = 0;
            for (; x <= w - 8 && x * bytes + need <= row.Length; x += 8)
            {
                Vector256<ulong> lo = PackedWords.Load(row, x, step), hi = PackedWords.Load(row, x + 4, step);
                PackedWords.Component(lo, hi, or).CopyTo(r.Slice(x, 8));
                PackedWords.Component(lo, hi, og).CopyTo(g.Slice(x, 8));
                PackedWords.Component(lo, hi, ob).CopyTo(b.Slice(x, 8));
                if (alpha) PackedWords.Component(lo, hi, oa).CopyTo(a.Slice(x, 8));
            }
            for (; x < w; x++)
            {
                (r[x], g[x], b[x]) = (U16.Get(row, x * step + or), U16.Get(row, x * step + og), U16.Get(row, x * step + ob));
                if (alpha) a[x] = U16.Get(row, x * step + oa);
            }
            Row(_row[0], _row[1], _row[2], _row[3]);
            var max = Vector256.Create(Max);
            for (x = 0; x <= w - 8 && x * bytes + need <= row.Length; x += 8)
            {
                Vector256<uint> vr = Words8(r, x, max), vg = Words8(g, x, max), vb = Words8(b, x, max);
                var lo = Vector256.WidenLower(vr) << 16 * or | Vector256.WidenLower(vg) << 16 * og | Vector256.WidenLower(vb) << 16 * ob;
                var hi = Vector256.WidenUpper(vr) << 16 * or | Vector256.WidenUpper(vg) << 16 * og | Vector256.WidenUpper(vb) << 16 * ob;
                if (alpha)
                {
                    var va = Words8(a, x, max);
                    lo |= Vector256.WidenLower(va) << 16 * oa;
                    hi |= Vector256.WidenUpper(va) << 16 * oa;
                }
                else if (step == 4)
                {
                    var keep = Vector256.Create(0xffffUL << 16 * oa);
                    lo |= PackedWords.Load(row, x, step) & keep;
                    hi |= PackedWords.Load(row, x + 4, step) & keep;
                }
                PackedWords.Store(to, x, step, lo);
                PackedWords.Store(to, x + 4, step, hi);
            }
            for (; x < w; x++)
            {
                if (step == 4 && !alpha) U16.Put(to, x * step + oa, U16.Get(row, x * step + oa));
                U16.Put(to, x * step + or, Floats.Clip(r[x], Max));
                U16.Put(to, x * step + og, Floats.Clip(g[x], Max));
                U16.Put(to, x * step + ob, Floats.Clip(b[x], Max));
                if (alpha) U16.Put(to, x * step + oa, Floats.Clip(a[x], Max));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Words8(ReadOnlySpan<float> s, int x, Vector256<int> max) => Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Create(s.Slice(x, 8))), default), max).AsUInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Bytes8(ReadOnlySpan<float> s, int x) => Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Create(s.Slice(x, 8))), default), Vector256.Create(255));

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

    /// <summary>The lightness of preserve_color.h for a row.</summary>
    private protected static void LightnessRow(int mode, ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<float> d, float limit)
    {
        var max = Vector256.Create(limit);
        for (int x = 0; x <= r.Length - 8; x += 8)
        {
            Vector256<float> vr = Vector256.Create(r.Slice(x, 8)), vg = Vector256.Create(g.Slice(x, 8)), vb = Vector256.Create(b.Slice(x, 8)), l;
            switch (mode)
            {
                case 1: l = Max3(vr, vg, vb) + Min3(vr, vg, vb); break;
                case 2: l = Max3(vr, vg, vb); break;
                case 3: l = (vr + vg + vb + Vector256<float>.One) / Vector256.Create(3f); break;
                case 4: l = vr + vg + vb; break;
                case 5:
                    (vr, vg, vb) = (vr / max, vg / max, vb / max);
                    l = Vector256.Sqrt(vr * vr + vg * vg + vb * vb);
                    break;
                default:
                    (vr, vg, vb) = (vr / max, vg / max, vb / max);
                    l = vr * vr * vr + vg * vg * vg + vb * vb * vb;
                    break;
            }
            l.CopyTo(d.Slice(x, 8));
        }
        if (mode == 6) foreach (ref float l in d[..r.Length]) l = MathF.Cbrt(l);
    }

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
