// kerndeint: deinterlacing with a vertical and temporal kernel. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: libavfilter/vf_w3fdif.c (LGPL), after the process of M. Weston (BBC): the low vertical frequencies come from the lines of the field, the
// high ones from the fields next to it. Its two sets of weights are used here, those of the longer kernel rounded to
// three digits. doc/filters.texi and "ffmpeg -h filter=kerndeint" for the options; the test for changes, borders and limits were measured
// (dotnet/licences/independent-filters.md).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Keeps one field and rebuilds the samples of the other one where the picture has changed since the last frame.</summary>
internal sealed class KernelDeinterlacer : VideoFilter
{
    /// <summary>Lines at the top and the bottom that are only copied from the other field.</summary>
    private const int Margin = 4;

    private int _threshold, _first;
    private bool _map, _sharp, _twoWay;
    private Frame? _last;
    private byte[] _changed = [], _zeros = [];

    protected internal override void Init()
    {
        (_threshold, _first) = (Options.I("thresh"), Options.B("order") ? 1 : 0);
        (_map, _sharp, _twoWay) = (Options.B("map"), Options.B("sharp"), Options.B("twoway"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        int bytes = (l.Desc.LineSize(0, l.Width) + 63) & ~31;
        (_changed, _zeros) = (new byte[bytes], new byte[bytes]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int h = PlaneH(In, p), bytes = In.Desc.LineSize(p, In.Width);
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(p, y, bytes);
                bool rebuild = (y & 1) == _first;
                if (rebuild && y >= Margin && y < h - Margin)
                {
                    Rebuild(f, d, p, y);
                    continue;
                }
                int from = !rebuild ? y : _first == 1 ? y - 1 : Math.Min(y + 1, h - 1);
                f.Row(p, from, bytes).CopyTo(d);
            }
        }
        if (_last is not null) Graph.Recycle(_last);
        _last = f;
        Send(0, o);
    }

    /// <summary>Line y of the frame before; there is black before the first one.</summary>
    private ReadOnlySpan<byte> Last(int p, int y, int bytes) => _last is null ? _zeros.AsSpan(0, bytes) : _last.Row(p, y, bytes);

    private void Rebuild(Frame f, Span<byte> d, int p, int y)
    {
        int n = d.Length;
        if (_threshold > 0 && _last is not null)
        {
            if (!FindChanges(f, p, y, n))
            {
                f.Row(p, y, n).CopyTo(d);
                return;
            }
        }
        else _changed.AsSpan(0, n).Fill(255);
        if (_map) Paint(d, f.Row(p, y, n), p);
        else if (_sharp) Long(f, d, p, y);
        else Short(f, d, p, y);
    }

    /// <summary>Marks the samples that differ by more than the threshold in this line or one of its neighbours.</summary>
    private bool FindChanges(Frame f, int p, int y, int n)
    {
        ReadOnlySpan<byte> a0 = f.Row(p, y - 1, n), a1 = f.Row(p, y, n), a2 = f.Row(p, y + 1, n);
        ReadOnlySpan<byte> b0 = _last!.Row(p, y - 1, n), b1 = _last.Row(p, y, n), b2 = _last.Row(p, y + 1, n);
        var t = Vector256.Create((byte)_threshold);
        var any = Vector256<byte>.Zero;
        bool found = false;
        int x = 0;
        for (; x <= n - 32; x += 32)
        {
            var most = Vector256.Max(Vector256.Max(Distance(a0[x..], b0[x..]), Distance(a1[x..], b1[x..])), Distance(a2[x..], b2[x..]));
            var m = Vector256.GreaterThan(most, t);
            any |= m;
            m.CopyTo(_changed, x);
        }
        for (; x < n; x++)
        {
            bool m = Math.Max(Math.Max(Math.Abs(a0[x] - b0[x]), Math.Abs(a1[x] - b1[x])), Math.Abs(a2[x] - b2[x])) > _threshold;
            found |= m;
            _changed[x] = m ? (byte)255 : (byte)0;
        }
        return found || any != Vector256<byte>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<byte> Distance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            Vector256<byte> u = Vector256.Create(a), v = Vector256.Create(b);
            return Vector256.Max(u, v) - Vector256.Min(u, v);
        }
    }

    /// <summary>map: shows in white what would be rebuilt.</summary>
    private void Paint(Span<byte> d, ReadOnlySpan<byte> s, int p)
    {
        bool rgb = In.Desc.Has(PixFmtFlags.Rgb);
        int step = In.Desc.PlaneCount > 1 ? 1 : 4;
        for (int x = 0; x < d.Length; x += step)
        {
            int n = Math.Min(step, d.Length - x);
            bool any = _changed.AsSpan(x, n).ContainsAnyExcept((byte)0);
            for (int i = x; i < x + n; i++) d[i] = !any ? s[i] : rgb ? (byte)255 : p > 0 || step > 1 && (i & 1) == 1 ? (byte)128 : (byte)235;
        }
    }

    /// <summary>The smallest and largest result for even and odd bytes: the nominal range of the format.</summary>
    private (int Min, int MaxEven, int MaxOdd) Limits(int p) => In.Desc.Has(PixFmtFlags.Rgb) ? (0, 255, 255) : In.Desc.PlaneCount == 1 ? (16, 235, 240) : p == 0 ? (16, 235, 235) : (16, 240, 240);

    private void Short(Frame f, Span<byte> d, int p, int y)
    {
        int n = d.Length;
        ReadOnlySpan<byte> up = f.Row(p, y - 1, n), down = f.Row(p, y + 1, n), old = f.Row(p, y, n);
        ReadOnlySpan<byte> l0 = Last(p, y - 2, n), l1 = Last(p, y, n), l2 = Last(p, y + 2, n);
        ReadOnlySpan<byte> c0 = f.Row(p, y - 2, n), c2 = f.Row(p, y + 2, n);
        var (min, maxE, maxO) = Limits(p);
        Vector256<short> lo = Vector256.Create((short)min), hi = Vector256.Create(maxE | maxO << 16).AsInt16();
        int x = 0;
        for (; x <= n - 16; x += 16)
        {
            var v = (Load(up, x) + Load(down, x) << 3) + (Load(l1, x) << 1) - Load(l0, x) - Load(l2, x);
            if (_twoWay) v += (Load(old, x) << 1) - Load(c0, x) - Load(c2, x);
            var r = Vector256.Min(Vector256.Max(v >> 4, lo), hi);
            var b = Vector128.Narrow(r.GetLower().AsUInt16(), r.GetUpper().AsUInt16());
            Vector128.ConditionalSelect(Vector128.Create((ReadOnlySpan<byte>)_changed.AsSpan(x, 16)), b, Vector128.Create(old.Slice(x, 16))).CopyTo(d[x..]);
        }
        for (; x < n; x++)
        {
            int v = 8 * (up[x] + down[x]) + 2 * l1[x] - l0[x] - l2[x];
            if (_twoWay) v += 2 * old[x] - c0[x] - c2[x];
            d[x] = _changed[x] == 0 ? old[x] : (byte)Math.Clamp(v >> 4, min, (x & 1) == 0 ? maxE : maxO);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(ReadOnlySpan<byte> s, int x) => Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16();

    private void Long(Frame f, Span<byte> d, int p, int y)
    {
        int n = d.Length;
        ReadOnlySpan<byte> near0 = f.Row(p, y - 1, n), near1 = f.Row(p, y + 1, n), far0 = f.Row(p, y - 3, n), far1 = f.Row(p, y + 3, n), old = f.Row(p, y, n);
        ReadOnlySpan<byte> l0 = Last(p, y - 4, n), l1 = Last(p, y - 2, n), l2 = Last(p, y, n), l3 = Last(p, y + 2, n), l4 = Last(p, y + 4, n);
        ReadOnlySpan<byte> c0 = f.Row(p, y - 4, n), c1 = f.Row(p, y - 2, n), c3 = f.Row(p, y + 2, n), c4 = f.Row(p, y + 4, n);
        var (min, maxE, maxO) = Limits(p);
        Vector128<short> lo = Vector128.Create((short)min), hi = Vector128.Create(maxE | maxO << 16).AsInt16();
        int x = 0;
        for (; x <= n - 8; x += 8)
        {
            // one-way: the outer line of the field before is used once, with twice the weight
            Vector128<short> centre = Eight(l2, x), inner = Eight(l1, x) + Eight(l3, x), outer = Eight(l0, x) << 1;
            if (_twoWay)
            {
                centre += Eight(old, x);
                inner += Eight(c1, x) + Eight(c3, x);
                outer = Eight(l0, x) + Eight(l4, x) + Eight(c0, x) + Eight(c4, x);
            }
            Vector128<short> near = Eight(near0, x) + Eight(near1, x), far = Eight(far0, x) + Eight(far1, x);
            var v = Vector128.Narrow(Weigh(near, centre, inner, far, outer), Weigh(High(near), High(centre), High(inner), High(far), High(outer)));
            v = Vector128.Min(Vector128.Max(v, lo), hi);
            ulong keep = BinaryPrimitives.ReadUInt64LittleEndian(_changed.AsSpan(x, 8)), was = BinaryPrimitives.ReadUInt64LittleEndian(old.Slice(x, 8));
            BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(x, 8), Vector128.Narrow(v.AsUInt16(), v.AsUInt16()).AsUInt64().ToScalar() & keep | was & ~keep);
        }
        for (; x < n; x++)
        {
            int centre = l2[x], inner = l1[x] + l3[x], outer = 2 * l0[x];
            if (_twoWay) (centre, inner, outer) = (centre + old[x], inner + c1[x] + c3[x], l0[x] + l4[x] + c0[x] + c4[x]);
            double v = 0.526 * (near0[x] + near1[x]) + 0.170 * centre - 0.116 * inner - 0.026 * (far0[x] + far1[x]) + 0.031 * outer;
            d[x] = _changed[x] == 0 ? old[x] : (byte)Math.Clamp((int)Math.Floor(v), min, (x & 1) == 0 ? maxE : maxO);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Eight(ReadOnlySpan<byte> s, int x) =>
        Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(x, 8))).AsByte()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> High(Vector128<short> v) => Vector128.Create(v.GetUpper(), v.GetUpper());

    /// <summary>The long kernel for the lower four samples, rounded down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Weigh(Vector128<short> near, Vector128<short> centre, Vector128<short> inner, Vector128<short> far, Vector128<short> outer)
    {
        var v = D(near) * 0.526 + D(centre) * 0.170 - D(inner) * 0.116 - D(far) * 0.026 + D(outer) * 0.031;
        v = Vector256.Floor(v);
        return Avx.IsSupported ? Avx.ConvertToVector128Int32(v) : Vector256.Narrow(Vector256.ConvertToInt64(v), Vector256<long>.Zero).GetLower();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<double> D(Vector128<short> s) => Avx.IsSupported
            ? Avx.ConvertToVector256Double(Vector128.WidenLower(s))
            : Vector256.ConvertToDouble(Vector256.WidenLower(Vector128.WidenLower(s).ToVector256()));
    }
}
