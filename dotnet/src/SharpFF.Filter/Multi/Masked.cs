// Port of libavfilter/vf_maskedclamp.c, vf_maskedminmax.c, vf_maskedthreshold.c, vf_maskedmerge.c, vf_threshold.c, vf_multiply.c,
// vf_limitdiff.c, vf_midequalizer.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterMultiMore()
    {
        Add("maskedclamp", static () => new MaskedClampFilter());
        Add("maskedmin", static () => new MaskedMinMaxFilter(false));
        Add("maskedmax", static () => new MaskedMinMaxFilter(true));
        Add("maskedthreshold", static () => new MaskedThresholdFilter());
        Add("maskedmerge", static () => new MaskedMergeFilter());
        Add("threshold", static () => new ThresholdFilter());
        Add("multiply", static () => new VideoMultiplyFilter());
        Add("limitdiff", static () => new LimitDiffFilter());
        Add("midequalizer", static () => new MidEqualizerFilter());
        RegisterMultiFrame();
    }

    static partial void RegisterMultiFrame();
}

public sealed class MaskedClampFilter : RowSyncFilter
{
    private int _under, _over;

    protected internal override void Init()
    {
        SetInputs(3);
        PlaneMask = Options.I("planes");
    }

    protected override void Ready() => (_under, _over) = (Math.Min(Options.I("undershoot"), Max), Math.Min(Options.I("overshoot"), Max));

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        if (Wide) RowOps.Run<ushort, Op<ushort>>(new(RowOps.All<ushort>(_under), RowOps.All<ushort>(_over)), a, b, c, c, dst);
        else RowOps.Run<byte, Op<byte>>(new(RowOps.All<byte>(_under), RowOps.All<byte>(_over)), a, b, c, c, dst);
    }

    private readonly struct Op<T>(Vector256<T> under, Vector256<T> over) : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) =>
            Vector256.Min(Vector256.Max(a, Vector256.SubtractSaturate(b, under)), Vector256.AddSaturate(c, over));
    }

    protected override void OnOptionsChanged() => (PlaneMask, _under, _over) = (Options.I("planes"), Options.I("undershoot") & (Depth > 8 ? 65535 : 255), Options.I("overshoot") & (Depth > 8 ? 65535 : 255));
}

public sealed class MaskedMinMaxFilter(bool max) : RowSyncFilter
{
    protected internal override void Init()
    {
        SetInputs(3);
        PlaneMask = Options.I("planes");
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        if (Float) { if (max) RowOps.Run<float, MaxOp<float>>(default, a, b, c, c, dst); else RowOps.Run<float, MinOp<float>>(default, a, b, c, c, dst); }
        else if (Wide) { if (max) RowOps.Run<ushort, MaxOp<ushort>>(default, a, b, c, c, dst); else RowOps.Run<ushort, MinOp<ushort>>(default, a, b, c, c, dst); }
        else if (max) RowOps.Run<byte, MaxOp<byte>>(default, a, b, c, c, dst);
        else RowOps.Run<byte, MinOp<byte>>(default, a, b, c, c, dst);
    }

    private readonly struct MinOp<T> : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) =>
            Vector256.ConditionalSelect(Vector256.LessThan(RowOps.AbsDiff(a, c), RowOps.AbsDiff(a, b)), c, b);
    }

    private readonly struct MaxOp<T> : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) =>
            Vector256.ConditionalSelect(Vector256.GreaterThan(RowOps.AbsDiff(a, c), RowOps.AbsDiff(a, b)), c, b);
    }

    protected override void OnOptionsChanged() => PlaneMask = Options.I("planes");
}

public sealed class MaskedThresholdFilter : RowSyncFilter
{
    private int _threshold;
    private bool _diff;
    protected override int CopyFrom => 1;

    protected internal override void Init()
    {
        SetInputs(2);
        (PlaneMask, _threshold, _diff) = (Options.I("planes"), Options.I("threshold"), Options.I("mode") == 1);
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        // a threshold above the largest sample value always applies
        bool all = _threshold > (Wide ? 65535 : 255);
        if (all && !_diff) { a.CopyTo(dst); return; }
        if (all) { dst.Clear(); return; }
        if (Wide) { if (_diff) RowOps.Run<ushort, DiffOp<ushort>>(new(RowOps.All<ushort>(_threshold)), a, b, b, b, dst); else RowOps.Run<ushort, AbsOp<ushort>>(new(RowOps.All<ushort>(_threshold)), a, b, b, b, dst); }
        else if (_diff) RowOps.Run<byte, DiffOp<byte>>(new(RowOps.All<byte>(_threshold)), a, b, b, b, dst);
        else RowOps.Run<byte, AbsOp<byte>>(new(RowOps.All<byte>(_threshold)), a, b, b, b, dst);
    }

    private readonly struct AbsOp<T>(Vector256<T> t) : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) => Vector256.ConditionalSelect(Vector256.LessThanOrEqual(RowOps.AbsDiff(a, b), t), a, b);
    }

    private readonly struct DiffOp<T>(Vector256<T> t) : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) =>
            Vector256.ConditionalSelect(Vector256.LessThanOrEqual(Vector256.SubtractSaturate(b, a), t), Vector256.SubtractSaturate(b, t), a);
    }

    protected override void OnOptionsChanged() => (PlaneMask, _threshold) = (Options.I("planes"), Options.I("threshold"));
}

public sealed class MaskedMergeFilter : RowSyncFilter
{
    protected internal override void Init()
    {
        SetInputs(3);
        PlaneMask = Options.I("planes");
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        if (Float) RowOps.Run<float, FloatOp>(default, a, b, c, c, dst);
        else if (Wide) RowOps.Run<ushort, WideOp>(new(Vector256.Create((ushort)Max), Vector256.Create((uint)(Max / 2)), Depth), a, b, c, c, dst);
        else RowOps.Run<byte, ByteOp>(default, a, b, c, c, dst);
    }

    private readonly struct FloatOp : IRowOp<float>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<float> Do(Vector256<float> a, Vector256<float> b, Vector256<float> c, Vector256<float> d) => a * (Vector256<float>.One - c) + (c * b + Vector256<float>.Zero) + Vector256<float>.Zero;
    }

    private readonly struct ByteOp : IRowOp<byte>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Do(Vector256<byte> a, Vector256<byte> b, Vector256<byte> c, Vector256<byte> d)
        {
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var (cl, ch) = Vector256.Widen(c);
            return Vector256.Narrow(Half(al, bl, cl), Half(ah, bh, ch));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> Half(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m)
        {
            var s = a * (Vector256.Create((ushort)255) - m) + m * b + Vector256.Create((ushort)128);
            return s + (s >> 8) >> 8;
        }
    }

    private readonly struct WideOp(Vector256<ushort> max, Vector256<uint> half, int depth) : IRowOp<ushort>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<ushort> Do(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d)
        {
            var i = max - c;
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var (cl, ch) = Vector256.Widen(c);
            var (il, ih) = Vector256.Widen(i);
            var l = al * il + bl * cl + half;
            var h = ah * ih + bh * ch + half;
            l = l + (l >> depth) + Vector256<uint>.One >> depth;
            h = h + (h >> depth) + Vector256<uint>.One >> depth;
            return Vector256.Narrow(l, h);
        }
    }

    protected override void OnOptionsChanged() => PlaneMask = Options.I("planes");
}

public sealed class ThresholdFilter : RowSyncFilter
{
    protected override SyncExtend After => SyncExtend.Stop;

    protected internal override void Init()
    {
        SetInputs(4);
        PlaneMask = Options.I("planes");
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        if (Wide) RowOps.Run<ushort, Op<ushort>>(default, a, b, c, d, dst);
        else RowOps.Run<byte, Op<byte>>(default, a, b, c, d, dst);
    }

    private readonly struct Op<T> : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) => Vector256.ConditionalSelect(Vector256.Equals(Vector256.Min(a, b), a), c, d);
    }

    protected override void OnOptionsChanged() => PlaneMask = Options.I("planes");
}

public sealed class VideoMultiplyFilter : RowSyncFilter
{
    protected override int CopyFrom => 1;

    protected internal override void Init()
    {
        SetInputs(2);
        PlaneMask = Options.I("planes");
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst) =>
        RowOps.Run<float, Op>(new(Options.F("scale"), Options.F("offset")), a, b, b, b, dst);

    private readonly struct Op(float scale, float offset) : IRowOp<float>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<float> Do(Vector256<float> a, Vector256<float> b, Vector256<float> c, Vector256<float> d) => a * ((b + Vector256.Create(offset)) * scale);
    }

    protected override void OnOptionsChanged() => PlaneMask = Options.I("planes");
}

public sealed class LimitDiffFilter : RowSyncFilter
{
    private int _t1, _t2;

    protected internal override void Init()
    {
        SetInputs(Options.B("reference") ? 3 : 2);
        PlaneMask = Options.I("planes");
    }

    protected override void Ready()
    {
        _t1 = ToInt32(Options.F("threshold") * Max);
        _t2 = ToInt32(_t1 * Options.F("elasticity"));
    }

    protected override void Row(int plane, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, Span<byte> dst)
    {
        if (c.IsEmpty) c = b;
        if (Wide) Row<U16>(a, b, c, dst); else Row<U8>(a, b, c, dst);
    }

    private void Row<T>(ReadOnlySpan<byte> f, ReadOnlySpan<byte> s, ReadOnlySpan<byte> r, Span<byte> d) where T : struct, IPix
    {
        int w = d.Length / T.Size, t1 = _t1, t2 = _t2, max = Max;
        for (int x = 0; x < w; x++)
        {
            int v = T.Get(f, x), o = T.Get(s, x), diff = Math.Abs(v - T.Get(r, x));
            T.Put(d, x, diff <= t1 ? v : diff >= t2 ? o : Math.Clamp(o + (v - o) * (t2 - diff) / (t2 - t1), 0, max));
        }
    }

    protected override void OnOptionsChanged() => PlaneMask = Options.I("planes");
}

public sealed class MidEqualizerFilter : SyncFilter
{
    private readonly float[][] _hist = new float[2][];
    private int[] _change = [];
    private int _mask;

    protected internal override void Init()
    {
        SetInputs(2);
        _mask = Options.I("planes");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int n = 1 << Depth;
        (_hist[0], _hist[1], _change) = (new float[n], new float[n], new int[n]);
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        Frame a = Sync.Peek(0)!, b = Sync.Peek(1)!, o;
        if (!Enabled) o = Clone(a);
        else
        {
            o = NewLike(a);
            for (int p = 0; p < Out.Desc.PlaneCount; p++)
            {
                if ((_mask >> p & 1) == 0) CopyPlane(o, p, a, p, PlaneW(p) * (Depth > 8 ? 2 : 1), PlaneH(p));
                else if (Depth > 8) Plane<U16>(a, b, o, p);
                else Plane<U8>(a, b, o, p);
            }
        }
        o.Pts = SyncPts;
        Send(0, o);
    }

    private static void Histogram<T>(Frame f, int p, int w, int h, float[] hist) where T : struct, IPix
    {
        Array.Clear(hist);
        int max = hist.Length - 1;
        float size = hist.Length;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++) hist[Math.Min(T.Get(s, x), max)]++;
        }
        for (int i = 0; i < max; i++)
        {
            hist[i + 1] += hist[i];
            hist[i] /= size;
        }
        hist[max] /= size;
    }

    private void Plane<T>(Frame a, Frame b, Frame o, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = _change.Length;
        Histogram<T>(a, p, w, h, _hist[0]);
        Histogram<T>(b, p, PlaneW(Inputs[1]!, p), PlaneH(Inputs[1]!, p), _hist[1]);
        for (int i = 0, j = 0; i < n; i++)
        {
            while (j < n && _hist[1][j] < _hist[0][i]) j++;
            _change[i] = (i + j) / 2;
        }
        for (int y = 0; y < h; y++)
        {
            Span<byte> s = a.Row(p, y, w * T.Size), d = o.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++) T.Put(d, x, T.Size == 1 ? Math.Min(_change[s[x]], 255) : _change[Math.Min(T.Get(s, x), n - 1)]);
        }
    }
}
