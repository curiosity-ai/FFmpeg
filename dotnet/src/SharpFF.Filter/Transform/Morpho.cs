// Port of libavfilter/vf_morpho.c (MIT; Copyright (c) 2016 ReneBrals, Copyright (c) 2021 Paul B Mahol).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransformLast()
    {
        Add("morpho", static () => new MorphoFilter());
        RegisterTransformFinal();
    }

    static partial void RegisterTransformFinal();
}

public sealed class MorphoFilter : SyncFilter
{
    /// <summary>The runs of a structuring element. Rows of minima or maxima are kept for the lengths in Lengths; other lengths are made of two overlapping ones.</summary>
    private sealed class Element
    {
        public readonly List<(int X, int Y, int Length)> Runs = [];
        public readonly List<int> Sorted = [], Lengths = [];
        public int MinX, MinY, MaxY;
        public bool Ready;
        /// <summary>Per row (modulo the height of the element) and length: a padded line of samples.</summary>
        public byte[] Table = [];

        public void Add(int x, int y, int length)
        {
            Runs.Add((x, y, length));
            Sorted.Add(length);
            (MinX, MinY, MaxY) = (Math.Min(MinX, x), Math.Min(MinY, y), Math.Max(MaxY, y));
        }

        public void Clear()
        {
            Runs.Clear();
            Sorted.Clear();
            Lengths.Clear();
            (MinX, MinY, MaxY) = (0, int.MaxValue, int.MinValue);
        }

        public void Finish()
        {
            Sorted.Sort();
            Lengths.Add(1);
            int value = 1;
            foreach (int l in Sorted)
            {
                if (l == value) continue;
                for (; 2 * value < l; value *= 2) Lengths.Add(2 * value);
                Lengths.Add(value = l);
            }
            Ready = true;
        }
    }

    private readonly Element[] _elements = [new(), new(), new(), new()];
    private byte[] _temp = [];

    protected internal override void Init() => SetInputs(2);

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height, o.TimeBase, o.Sar, o.FrameRate) = (In.Width, In.Height, In.TimeBase, In.Sar, In.FrameRate);
        Sync.ConfigureDual(In, Inputs[1]!, Options);
        o.TimeBase = Sync.TimeBase;
        _temp = new byte[In.Width * In.Height * 2];
    }

    private static void Build<T>(Element e, Frame s, int p, int w, int h, int depth) where T : struct, IPix
    {
        e.Clear();
        int middle = 1 << (depth - 1), cx = (w - 1) / 2, cy = (h - 1) / 2;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> r = s.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                if (T.Get(r, x) < middle) continue;
                int start = x;
                while (x < w && T.Get(r, x) >= middle) x++;
                e.Add(start - cx, y - cy, x - start);
            }
        }
        if (e.Runs.Count > 0) e.Finish();
    }

    private static void Combine<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, bool max) where T : unmanaged, INumber<T>
    {
        int x = 0;
        a = a[..d.Length];
        b = b[..d.Length];
        for (; x <= d.Length - 32; x += 32)
        {
            Vector256<T> u = Vector256.Create(a.Slice(x, 32)).As<byte, T>(), v = Vector256.Create(b.Slice(x, 32)).As<byte, T>();
            (max ? Vector256.Max(u, v) : Vector256.Min(u, v)).AsByte().CopyTo(d[x..]);
        }
        if (typeof(T) == typeof(byte)) for (; x < d.Length; x++) d[x] = max ? Math.Max(a[x], b[x]) : Math.Min(a[x], b[x]);
        else for (; x < d.Length; x += 2) U16.Put(d[x..], 0, max ? Math.Max(U16.Get(a[x..], 0), U16.Get(b[x..], 0)) : Math.Min(U16.Get(a[x..], 0), U16.Get(b[x..], 0)));
    }

    /// <summary>Erosion or dilation; samples outside the plane do not count.</summary>
    private static void Apply<T>(Element e, ReadOnlySpan<byte> s, int ss, Span<byte> d, int ds, int w, int h, int size, bool max) where T : unmanaged, INumber<T>
    {
        int pad = -e.MinX * size, n = w * size, line = pad + n, count = e.Lengths.Count, rows = e.MaxY - e.MinY + 1;
        byte neutral = max ? (byte)0 : (byte)255;
        if (e.Table.Length < rows * count * line) e.Table = new byte[rows * count * line];
        for (int y = e.MinY; y < h + e.MaxY; y++)
        {
            // the lines of source row y
            var t = e.Table.AsSpan(((y - e.MinY) % rows) * count * line, count * line);
            if ((uint)y < (uint)h)
            {
                t[..pad].Fill(neutral);
                s.Slice(y * ss, n).CopyTo(t[pad..]);
                for (int i = 1; i < count; i++)
                {
                    ReadOnlySpan<byte> a = t.Slice((i - 1) * line, line);
                    var b = t.Slice(i * line, line);
                    int shift = Math.Min((e.Lengths[i] - e.Lengths[i - 1]) * size, line);
                    Combine<T>(a, a[shift..], b[..(line - shift)], max);
                    a[(line - shift)..].CopyTo(b[(line - shift)..]);
                }
            }
            else t.Fill(neutral);
            int at = y - e.MaxY;
            if (at < 0 || at >= h) continue;
            var o = d.Slice(at * ds, n);
            o.Fill(neutral);
            foreach (var (x, dy, length) in e.Runs)
            {
                int i = 0, row = (at + dy - e.MinY) % rows, skip = pad + x * size, m = Math.Clamp(w - x, 0, w) * size;
                while (e.Lengths[i] < length) i++;
                if (m > 0) Combine<T>(o, e.Table.AsSpan((row * count + i) * line + skip, m), o[..m], max);
            }
        }
    }

    /// <summary>d = max(a - b, 0).</summary>
    private static void Subtract(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int size)
    {
        int x = 0;
        for (; x <= d.Length - 32; x += 32)
        {
            Vector256<byte> u = Vector256.Create(a.Slice(x, 32)), v = Vector256.Create(b.Slice(x, 32));
            (size == 1 ? Vector256.SubtractSaturate(u, v) : Vector256.SubtractSaturate(u.AsUInt16(), v.AsUInt16()).AsByte()).CopyTo(d[x..]);
        }
        if (size == 1) for (; x < d.Length; x++) d[x] = (byte)Math.Max(a[x] - b[x], 0);
        else for (; x < d.Length; x += 2) U16.Put(d[x..], 0, Math.Max(U16.Get(a[x..], 0) - U16.Get(b[x..], 0), 0));
    }

    protected override void OnEvent()
    {
        var f = DualGet(out var second);
        if (second == null) { Send(0, f); return; }
        var o = NewLike(f);
        int size = Depth > 8 ? 2 : 1, mode = Options.I("mode");
        for (int p = 0; p < In.Desc.NbComponents; p++)
        {
            var e = _elements[p];
            int w = PlaneW(p), h = PlaneH(p);
            if (!e.Ready || Options.I("structure") != 0)
            {
                e.Ready = false;
                int sw = PlaneW(Inputs[1]!, p), sh = PlaneH(Inputs[1]!, p);
                if (size == 1) Build<U8>(e, second, p, sw, sh, Depth);
                else Build<U16>(e, second, p, sw, sh, Depth);
                e.Ready = true;
            }
            if ((Options.I("planes") >> p & 1) == 0 || e.Runs.Count == 0) CopyPlane(o, p, f, p, w * size, h);
            else if (size == 1) Plane<byte>(e, f, o, p, w, h, 1, mode);
            else Plane<ushort>(e, f, o, p, w, h, 2, mode);
        }
        o.Pts = SyncPts;
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane<T>(Element e, Frame f, Frame o, int p, int w, int h, int size, int mode) where T : unmanaged, INumber<T>
    {
        ReadOnlySpan<byte> s = f.Data(p);
        var d = o.Data(p);
        int ss = f.Stride(p), ds = o.Stride(p), n = w * size;
        switch (mode)
        {
            case 0: Apply<T>(e, s, ss, d, ds, w, h, size, false); return;
            case 1: Apply<T>(e, s, ss, d, ds, w, h, size, true); return;
            case 4:
                Apply<T>(e, s, ss, d, ds, w, h, size, true);
                Apply<T>(e, s, ss, _temp, n, w, h, size, false);
                break;
            default:
                bool close = mode is 3 or 6;
                Apply<T>(e, s, ss, _temp, n, w, h, size, close);
                Apply<T>(e, _temp, n, d, ds, w, h, size, !close);
                break;
        }
        for (int y = 0; y < h; y++)
        {
            var r = d.Slice(y * ds, n);
            if (mode == 4) Subtract(r, _temp.AsSpan(y * n, n), r, size);
            else if (mode == 5) Subtract(s.Slice(y * ss, n), r, r, size);
            else if (mode == 6) Subtract(r, s.Slice(y * ss, n), r, size);
        }
    }
}
