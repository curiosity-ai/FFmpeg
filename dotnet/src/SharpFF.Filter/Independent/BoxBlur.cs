// The boxblur filter. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, libavfilter/boxblur.c (LGPL, radius expressions and their checks), the definition of the box mean;
// edge and rounding rules were measured with the ffmpeg program.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Repeated box means: all horizontal passes, then all vertical ones. The picture is mirrored at its edges.</summary>
internal sealed class BoxBlurFilter : VideoFilter
{
    private readonly record struct Box(int Radius, int Power);

    private readonly Box[] _boxes = new Box[4];
    private byte[] _front = [], _back = [], _line = [];
    private uint[] _sums = [];
    private ushort[] _narrowSums = [];

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        int w = l.Width, h = l.Height, cw = w >> d.Log2ChromaW, ch = h >> d.Log2ChromaH;
        string radius = Options.Str("luma_radius");
        int power = Options.I("luma_power");
        _boxes[0] = Parse("luma", radius, power, w, h);
        _boxes[1] = _boxes[2] = Parse("chroma", radius, power, cw, ch);
        _boxes[3] = Parse("alpha", radius, power, w, h);

        int bytes = 0, rows = h, size = (d.Comp[0].Depth + 7) / 8;
        for (int p = 0; p < d.PlaneCount; p++) bytes = Math.Max(bytes, RowBytes(l, p));
        (_front, _back, _line) = (new byte[bytes * rows], new byte[bytes * rows], new byte[bytes + 2 * size * (Math.Max(w, h) + 2)]);
        (_sums, _narrowSums) = (new uint[bytes / size], new ushort[bytes / size]);

        Box Parse(string part, string inherited, int inheritedPower, int width, int height)
        {
            string text = Options.Get(part + "_radius") is { Length: > 0 } s ? s : inherited;
            int p = Options.I(part + "_power"), max = Math.Min(width, height);
            int r = ToInt32(Expr.Evaluate(text, ["w", "h", "cw", "ch", "hsub", "vsub"], [w, h, cw, ch, 1 << d.Log2ChromaW, 1 << d.Log2ChromaH]));
            if (r < 0 || 2L * r >= max) throw Invalid($"Invalid {part}_param radius value {r}, must be >= 0 and < {max / 2}");
            return new(r, p < 0 ? inheritedPower : p);
        }
    }

    private static int Channels(PixFmtDescriptor d, int plane) => d.Comp.Count(c => c.Plane == plane);
    private static int RowBytes(Link l, int p) => PlaneW(l, p) * Channels(l.Desc, p) * ((l.Desc.Comp[0].Depth + 7) / 8);

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int bytes = RowBytes(In, p), rows = PlaneH(p), channels = Channels(In.Desc, p);
            var box = _boxes[In.Desc.NbComponents == 2 && p == 1 ? 3 : p];
            if (box.Radius == 0 || box.Power == 0) CopyPlane(o, p, f, p, bytes, rows);
            else if (Depth > 8) Blur<U16>(f, o, p, bytes, rows, channels, box);
            else Blur<U8>(f, o, p, bytes, rows, channels, box);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Blur<T>(Frame f, Frame o, int plane, int bytes, int rows, int channels, Box box) where T : struct, IPix
    {
        var (radius, power) = box;
        int length = 2 * radius + 1;
        uint scale = (uint)((65536 + radius) / length);
        for (int y = 0; y < rows; y++)
        {
            var row = _front.AsSpan(y * bytes, bytes);
            f.Row(plane, y, bytes).CopyTo(row);
            for (int i = 0; i < power; i++)
                for (int c = 0; c < channels; c++)
                    Horizontal<T>(row, _line, channels, c, radius, scale);
        }
        for (int i = 1; i < power; i++)
        {
            Vertical<T>(null, plane, bytes, rows, radius, scale);
            (_front, _back) = (_back, _front);
        }
        Vertical<T>(o, plane, bytes, rows, radius, scale);
    }

    private static void Horizontal<T>(Span<byte> row, byte[] buffer, int step, int channel, int radius, uint scale) where T : struct, IPix
    {
        int n = row.Length / T.Size / step, length = 2 * radius + 1;
        var line = buffer.AsSpan(0, (n + length) * T.Size);
        var middle = line.Slice(radius * T.Size, n * T.Size);
        if (step == 1) row.CopyTo(middle);
        else
            for (int x = 0; x < n; x++) T.Put(middle, x, T.Get(row, x * step + channel));
        for (int i = 1; i <= radius; i++)
        {
            T.Put(line, radius - i, T.Get(middle, i - 1));
            T.Put(line, radius + n - 1 + i, T.Get(middle, n - i));
        }
        T.Put(line, n + length - 1, 0); // read, but not used, after the last sample
        uint sum = 0;
        for (int i = 0; i < length; i++) sum += (uint)T.Get(line, i);
        if (T.Size == 1 && step == 1)
        {
            ReadOnlySpan<byte> leaves = line[..n], enters = line.Slice(length, n);
            var d = row[..n];
            for (int x = 0; x < d.Length; x++)
            {
                d[x] = (byte)(sum * scale + 32768 >> 16);
                sum += (uint)(enters[x] - leaves[x]);
            }
            return;
        }
        for (int x = 0; x < n; x++)
        {
            T.Put(row, x * step + channel, (int)(sum * scale + 32768 >> 16));
            sum += (uint)(T.Get(line, x + length) - T.Get(line, x));
        }
    }

    /// <summary>One vertical pass from the front buffer to the output picture or, without one, to the back buffer.</summary>
    private void Vertical<T>(Frame? o, int plane, int bytes, int rows, int radius, uint scale) where T : struct, IPix
    {
        // the sums of 8-bit samples fit into 16 bits up to this radius
        bool narrow = T.Size == 1 && radius <= 128;
        int n = bytes / T.Size;
        var sums = _sums.AsSpan(0, n);
        var narrowSums = _narrowSums.AsSpan(0, narrow ? n : 0);
        if (narrow) narrowSums.Clear();
        else sums.Clear();
        for (int y = -radius; y <= radius; y++)
        {
            var r = Source(y);
            if (narrow) for (int x = 0; x < narrowSums.Length; x++) narrowSums[x] += r[x];
            else for (int x = 0; x < sums.Length; x++) sums[x] += (uint)T.Get(r, x);
        }
        for (int y = 0; y < rows; y++)
        {
            var d = o is null ? _back.AsSpan(y * bytes, bytes) : o.Row(plane, y, bytes);
            ReadOnlySpan<byte> enters = Source(Math.Min(y + radius + 1, rows + radius - 1)), leaves = Source(y - radius);
            if (narrow) Narrow(d, narrowSums, enters, leaves, (ushort)scale);
            else Wide<T>(d, sums, enters, leaves, scale);
        }

        ReadOnlySpan<byte> Source(int y) => _front.AsSpan((y < 0 ? -1 - y : y >= rows ? 2 * rows - 1 - y : y) * bytes, bytes);
    }

    private static void Narrow(Span<byte> d, Span<ushort> sums, ReadOnlySpan<byte> enters, ReadOnlySpan<byte> leaves, ushort scale)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var k = Vector256.Create(scale);
            for (; x <= d.Length - 32; x += 32)
            {
                var (a, b) = (Vector256.Create(sums.Slice(x, 16)), Vector256.Create(sums.Slice(x + 16, 16)));
                Vector256.Narrow(Mean(a, k), Mean(b, k)).CopyTo(d[x..]);
                var (e0, e1) = Vector256.Widen(Vector256.Create(enters.Slice(x, 32)));
                var (l0, l1) = Vector256.Widen(Vector256.Create(leaves.Slice(x, 32)));
                (a + e0 - l0).CopyTo(sums[x..]);
                (b + e1 - l1).CopyTo(sums[(x + 16)..]);
            }
        }
        for (; x < d.Length; x++)
        {
            d[x] = (byte)((uint)sums[x] * scale + 32768 >> 16);
            sums[x] += (ushort)(enters[x] - leaves[x]);
        }

        // the product's high half, rounded by the top bit of its low half
        static Vector256<ushort> Mean(Vector256<ushort> s, Vector256<ushort> k) => VectorMath.MultiplyHigh(s, k) + (s * k >> 15);
    }

    private static void Wide<T>(Span<byte> d, Span<uint> sums, ReadOnlySpan<byte> enters, ReadOnlySpan<byte> leaves, uint scale) where T : struct, IPix
    {
        int x = 0;
        var (k, half) = (Vector256.Create(scale), Vector256.Create(32768u));
        for (; x <= sums.Length - 8; x += 8)
        {
            var s = Vector256.Create(sums.Slice(x, 8));
            T.Store8(d, x, (s * k + half >> 16).AsInt32());
            (s + T.Load8(enters, x).AsUInt32() - T.Load8(leaves, x).AsUInt32()).CopyTo(sums[x..]);
        }
        for (; x < sums.Length; x++)
        {
            T.Put(d, x, (int)(sums[x] * scale + 32768 >> 16));
            sums[x] += (uint)(T.Get(enters, x) - T.Get(leaves, x));
        }
    }
}

internal static class VectorMath
{
    /// <summary>pmulhuw.</summary>
    public static Vector256<ushort> MultiplyHigh(Vector256<ushort> a, Vector256<ushort> b)
    {
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) return System.Runtime.Intrinsics.X86.Avx2.MultiplyHigh(a, b);
        var (a0, a1) = Vector256.Widen(a);
        var (b0, b1) = Vector256.Widen(b);
        return Vector256.Narrow(a0 * b0 >> 16, a1 * b1 >> 16);
    }

    /// <summary>pmulhw.</summary>
    public static Vector256<short> MultiplyHigh(Vector256<short> a, Vector256<short> b)
    {
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) return System.Runtime.Intrinsics.X86.Avx2.MultiplyHigh(a, b);
        var (a0, a1) = Vector256.Widen(a);
        var (b0, b1) = Vector256.Widen(b);
        return Vector256.Narrow(a0 * b0 >> 16, a1 * b1 >> 16);
    }
}
