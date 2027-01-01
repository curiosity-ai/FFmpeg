// Port of libavfilter/vf_pullup.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class PullupFilter : VideoFilter
{
    private sealed class Buffer
    {
        public byte[][]? Planes;
        public readonly int[] Lock = new int[2];
    }

    private sealed class FieldInfo
    {
        public int Parity, Breaks, Affinity;
        public bool HaveBreaks, HaveAffinity;
        public Buffer? Buffer;
        public int[] Diffs = [], Combs = [], Vars = [];
        public FieldInfo Prev = null!, Next = null!;
    }

    private const int BreakLeft = 1, BreakRight = 2;
    private int _mp, _metricW, _metricH, _offset, _strict;
    private FieldInfo _head = null!;
    private FieldInfo? _first, _last;
    private readonly Buffer[] _buffers = new Buffer[10];
    private bool _frameLock;
    private int _length, _parity;
    private readonly Buffer?[] _in = new Buffer?[4], _out = new Buffer?[2];
    private Buffer? _whole;

    protected internal override void ConfigureOutput(Link o)
    {
        _mp = Options.I("mp");
        _strict = Options.I("sb");
        if (_mp + 1 > In.Desc.PlaneCount) throw Invalid("input format does not have such plane");
        int jl = Options.I("jl"), jr = Options.I("jr"), jt = Options.I("jt"), jb = Options.I("jb");
        // borders that leave no area to measure count as no difference, unless the product is too negative to be aligned to 0 (the allocation fails in C)
        int w = (PlaneW(_mp) - (jl + jr << 3)) >> 3, h = (PlaneH(_mp) - (jt + jb << 1)) >> 3;
        if ((w * h + 15 & ~15) < 0) throw Invalid("The borders leave no area to measure");
        if (w <= 0 || h <= 0) (w, h) = (0, 0);
        (_metricW, _metricH, _offset) = (w, h, jl * 8 + jt * 2 * PlaneW(_mp));
        if (w > 0 && (_offset < 2 * PlaneW(_mp) || _offset + (8 * h + 1L) * PlaneW(_mp) > (long)PlaneW(_mp) * PlaneH(_mp) || w > PlaneW(_mp) / 8)) throw Invalid("The borders are outside the picture");
        for (int i = 0; i < 10; i++) _buffers[i] = new();
        FieldInfo first = NewField(), f = first;
        for (int i = 0; i < 8; i++)
        {
            var n = NewField();
            (f.Next, n.Prev) = (n, f);
            f = n;
        }
        (f.Next, first.Prev, _head) = (first, f, first);
    }

    private FieldInfo NewField()
    {
        int n = _metricW * _metricH;
        return new() { Diffs = new int[n], Combs = new int[n], Vars = new int[n] };
    }

    private static void Acquire(Buffer? b, int parity)
    {
        if (b is null) return;
        if ((parity + 1 & 1) != 0) b.Lock[0]++;
        if ((parity + 1 & 2) != 0) b.Lock[1]++;
    }

    private static void Release(Buffer? b, int parity)
    {
        if (b is null) return;
        if ((parity + 1 & 1) != 0) b.Lock[0]--;
        if ((parity + 1 & 2) != 0) b.Lock[1]--;
    }

    /// <summary>pullup_get_buffer for both parities.</summary>
    private Buffer? GetBuffer()
    {
        foreach (var b in _buffers)
            if (b.Lock[0] == 0 && b.Lock[1] == 0)
            {
                if (b.Planes is null)
                {
                    b.Planes = new byte[In.Desc.PlaneCount][];
                    for (int p = 0; p < b.Planes.Length; p++) b.Planes[p] = new byte[PlaneW(p) * PlaneH(p)];
                }
                Acquire(b, 2);
                return b;
            }
        return null;
    }

    private static int QueueLength(FieldInfo? begin, FieldInfo? end)
    {
        if (begin is null || end is null) return 0;
        int n = 1;
        for (var f = begin; f != end; f = f.Next) n++;
        return n;
    }

    private static void ComputeBreaks(FieldInfo f0)
    {
        FieldInfo f1 = f0.Next, f2 = f1.Next, f3 = f2.Next;
        if (f0.HaveBreaks) return;
        f0.HaveBreaks = true;
        if (f0.Buffer == f2.Buffer && f1.Buffer != f3.Buffer)
        {
            f2.Breaks |= BreakRight;
            return;
        }
        if (f0.Buffer != f2.Buffer && f1.Buffer == f3.Buffer)
        {
            f1.Breaks |= BreakLeft;
            return;
        }
        ReadOnlySpan<int> d2 = f2.Diffs, d3 = f3.Diffs;
        d3 = d3[..d2.Length];
        Vector256<int> left = default, right = default;
        int x = 0;
        for (; x <= d2.Length - 8; x += 8)
        {
            var l = Vector256.Create(d2.Slice(x, 8)) - Vector256.Create(d3.Slice(x, 8));
            left = Vector256.Max(left, l);
            right = Vector256.Max(right, -l);
        }
        var (maxL, maxR) = (Largest(left), Largest(right));
        for (; x < d2.Length; x++)
        {
            int l = d2[x] - d3[x];
            maxL = Math.Max(maxL, l);
            maxR = Math.Max(maxR, -l);
        }
        if (maxL + maxR < 128) return;
        if (maxL > 4 * maxR) f1.Breaks |= BreakLeft;
        if (maxR > 4 * maxL) f2.Breaks |= BreakRight;
    }

    private static int Largest(Vector256<int> v)
    {
        var h = Vector128.Max(v.GetLower(), v.GetUpper());
        h = Vector128.Max(h, Vector128.Shuffle(h, Vector128.Create(2, 3, 0, 1)));
        return Math.Max(h.GetElement(0), h.GetElement(1));
    }

    private static void ComputeAffinity(FieldInfo f)
    {
        if (f.HaveAffinity) return;
        f.HaveAffinity = true;
        if (f.Buffer == f.Next.Next.Buffer)
        {
            (f.Affinity, f.Next.Affinity, f.Next.Next.Affinity) = (1, 0, -1);
            f.Next.HaveAffinity = f.Next.Next.HaveAffinity = true;
            return;
        }
        ReadOnlySpan<int> vars = f.Vars, varsBefore = f.Prev.Vars, varsAfter = f.Next.Vars, combs = f.Combs, combsAfter = f.Next.Combs;
        int n = vars.Length, x = 0;
        varsBefore = varsBefore[..n];
        varsAfter = varsAfter[..n];
        combs = combs[..n];
        combsAfter = combsAfter[..n];
        Vector256<int> left = default, right = default;
        for (; x <= n - 8; x += 8)
        {
            var v = Vector256.Create(vars.Slice(x, 8));
            var l = Vector256.Max(Vector256.Create(combs.Slice(x, 8)) - (Vector256.Min(v, Vector256.Create(varsBefore.Slice(x, 8))) << 1), default)
                - Vector256.Max(Vector256.Create(combsAfter.Slice(x, 8)) - (Vector256.Min(v, Vector256.Create(varsAfter.Slice(x, 8))) << 1), default);
            left = Vector256.Max(left, l);
            right = Vector256.Max(right, -l);
        }
        var (maxL, maxR) = (Largest(left), Largest(right));
        for (; x < n; x++)
        {
            int v = vars[x];
            int l = Math.Max(combs[x] - 2 * Math.Min(v, varsBefore[x]), 0) - Math.Max(combsAfter[x] - 2 * Math.Min(v, varsAfter[x]), 0);
            maxL = Math.Max(maxL, l);
            maxR = Math.Max(maxR, -l);
        }
        if (maxL + maxR < 64) return;
        if (maxR > 6 * maxL) f.Affinity = -1;
        else if (maxL > 6 * maxR) f.Affinity = 1;
    }

    private int DecideLength()
    {
        int n = QueueLength(_first, _last);
        if (n < 4) return 0;
        FieldInfo f0 = _first!, f1 = f0.Next, f2 = f1.Next, f = f0;
        for (int i = 0; i < n - 1; i++, f = f.Next)
        {
            if (i < n - 3) ComputeBreaks(f);
            ComputeAffinity(f);
        }
        if (f0.Affinity == -1) return 1;
        int l = 0;
        f = f0;
        for (int i = 0; i < 3 && l == 0; i++, f = f.Next)
            if ((f.Breaks & BreakRight) != 0 || (f.Next.Breaks & BreakLeft) != 0) l = i + 1;
        if (l == 1 && _strict < 0) l = 0;
        return l switch
        {
            1 => 1 + (_strict < 1 && f0.Affinity == 1 && f1.Affinity == -1 ? 1 : 0),
            2 => 1 + (f1.Affinity != 1 ? 1 : 0),
            3 => 2 + (f2.Affinity != 1 ? 1 : 0),
            _ => f1.Affinity == 1 ? 1 : f1.Affinity == -1 ? 2 : f2.Affinity == -1 ? f0.Affinity == 1 ? 3 : 1 : 2,
        };
    }

    private bool GetFrame()
    {
        if (_first is null) return false;
        int n = DecideLength(), aff = _first.Next.Affinity;
        if (n == 0 || _frameLock) return false;
        _frameLock = true;
        (_length, _parity, _whole) = (n, _first.Parity, null);
        for (int i = 0; i < n; i++)
        {
            _in[i] = _first.Buffer;
            _first.Buffer = null;
            _first = _first.Next;
        }
        if (n == 3 && aff == 0) aff = _in[0] == _in[1] ? -1 : 1;
        _out[_parity] = n == 3 ? _in[1 + aff] : _in[0];
        _out[_parity ^ 1] = n == 1 ? null : _in[1];
        Acquire(_out[0], 0);
        Acquire(_out[1], 1);
        if (_out[0] == _out[1])
        {
            _whole = _out[0];
            Acquire(_whole, 2);
        }
        return true;
    }

    private void ReleaseFrame()
    {
        for (int i = 0; i < _length; i++) Release(_in[i], _parity ^ i & 1);
        Release(_out[0], 0);
        Release(_out[1], 1);
        Release(_whole, 2);
        _frameLock = false;
    }

    private void Metric(int[] dest, FieldInfo fa, int pa, FieldInfo fb, int pb, int kind)
    {
        if (fa.Buffer is null || fb.Buffer is null) return;
        if (fa.Buffer == fb.Buffer && pa == pb)
        {
            Array.Clear(dest);
            return;
        }
        int w = PlaneW(_mp), a = pa * w + _offset, b = pb * w + _offset, s = 2 * w, i = 0;
        ReadOnlySpan<byte> pA = fa.Buffer.Planes![_mp], pB = fb.Buffer.Planes![_mp];
        for (int y = 0; y < _metricH; y++, a += 8 * w, b += 8 * w)
        {
            int x = 0;
            if (Avx2.IsSupported && kind == 1)
                for (; x <= _metricW - 2; x += 2, i += 2)
                {
                    int ao = a + 8 * x, bo = b + 8 * x;
                    var sum = Vector256<short>.Zero;
                    Vector256<short> ra = W(pA, ao), above = W(pB, bo - s);
                    for (int j = 0; j < 4; j++)
                    {
                        Vector256<short> rb = W(pB, bo + j * s), below = W(pA, ao + (j + 1) * s);
                        sum += Vector256.Abs((ra << 1) - above - rb) + Vector256.Abs((rb << 1) - ra - below);
                        (ra, above) = (below, rb);
                    }
                    (dest[i], dest[i + 1]) = (Vector128.Sum(sum.GetLower()), Vector128.Sum(sum.GetUpper()));
                }
            else if (Avx2.IsSupported && kind != 1)
                for (; x <= _metricW - 4; x += 4, i += 4)
                {
                    int ao = a + 8 * x, bo = b + 8 * x;
                    var sum = Vector256<ushort>.Zero;
                    if (kind == 0) for (int j = 0; j < 4; j++) sum += Avx2.SumAbsoluteDifferences(Vector256.Create(pA.Slice(ao + j * s, 32)), Vector256.Create(pB.Slice(bo + j * s, 32)));
                    else
                    {
                        for (int j = 0; j < 3; j++) sum += Avx2.SumAbsoluteDifferences(Vector256.Create(pA.Slice(ao + j * s, 32)), Vector256.Create(pA.Slice(ao + (j + 1) * s, 32)));
                        sum <<= 2;
                    }
                    var q = sum.AsInt32();
                    (dest[i], dest[i + 1], dest[i + 2], dest[i + 3]) = (q[0], q[2], q[4], q[6]);
                }
            for (; x < _metricW; x++)
            {
                int ao = a + 8 * x, bo = b + 8 * x, v = 0;
                if (kind == 0) for (int j = 0; j < 4; j++) v += AbsSum(R(pA, ao + j * s) - R(pB, bo + j * s));
                else if (kind == 1)
                    for (int j = 0; j < 4; j++)
                    {
                        var (ra, rb) = (R(pA, ao + j * s), R(pB, bo + j * s));
                        v += AbsSum((ra << 1) - R(pB, bo + (j - 1) * s) - rb) + AbsSum((rb << 1) - ra - R(pA, ao + (j + 1) * s));
                    }
                else
                {
                    for (int j = 0; j < 3; j++) v += AbsSum(R(pA, ao + j * s) - R(pA, ao + (j + 1) * s));
                    v *= 4;
                }
                dest[i++] = v;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(ReadOnlySpan<byte> s, int i) => Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(i, 16)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> R(ReadOnlySpan<byte> s, int i) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[i..])).AsByte()).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int AbsSum(Vector128<short> v) => Vector128.Sum(Vector128.Abs(v));

    private void Submit(Buffer b, int parity)
    {
        if (_head.Next == _first)
        {
            var n = NewField();
            (n.Prev, n.Next) = (_head, _first);
            _head.Next = n;
            _first.Prev = n;
        }
        if (_last is not null && _last.Parity == parity) return;
        var f = _head;
        Acquire(b, parity);
        (f.Parity, f.Buffer, f.HaveBreaks, f.HaveAffinity, f.Breaks, f.Affinity) = (parity, b, false, false, 0, 0);
        Metric(f.Diffs, f, parity, f.Prev.Prev, parity, 0);
        Metric(f.Combs, parity != 0 ? f.Prev : f, 0, parity != 0 ? f : f.Prev, 1, 1);
        Metric(f.Vars, f, parity, f, -1, 2);
        _first ??= _head;
        _last = _head;
        _head = _head.Next;
    }

    private void CopyField(Buffer dst, Buffer src, int parity)
    {
        for (int p = 0; p < dst.Planes!.Length; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h >> 1; y++) src.Planes![p].AsSpan((2 * y + parity) * w, w).CopyTo(dst.Planes[p].AsSpan((2 * y + parity) * w));
        }
    }

    private void Pack()
    {
        for (int i = 0; i < 2; i++)
        {
            if (_out[i]!.Lock[i ^ 1] != 0) continue;
            _whole = _out[i];
            Acquire(_whole, 2);
            CopyField(_whole!, _out[i ^ 1]!, i ^ 1);
            return;
        }
        _whole = GetBuffer() ?? throw SharpFFException.InvalidData("pullup: no free buffer");
        CopyField(_whole, _out[0]!, 0);
        CopyField(_whole, _out[1]!, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (GetBuffer() is not { } b)
        {
            Log.Warn($"[{Instance} @ 0x0] Could not get buffer!");
            if (GetFrame()) ReleaseFrame();
            Graph.Recycle(f);
            return;
        }
        for (int p = 0; p < b.Planes!.Length; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h; y++) f.Row(p, y, w).CopyTo(b.Planes[p].AsSpan(y * w));
        }
        int parity = (f.Flags & FrameFlags.Interlaced) != 0 && (f.Flags & FrameFlags.TopFieldFirst) == 0 ? 1 : 0;
        Submit(b, parity);
        Submit(b, parity ^ 1);
        if (f.RepeatPict != 0) Submit(b, parity);
        Release(b, 2);
        for (int tries = 0; ; tries++)
        {
            if (!GetFrame()) break;
            if (_length >= 2)
            {
                if (_whole is null) Pack();
                var o = NewLike(f);
                for (int p = 0; p < b.Planes.Length; p++)
                {
                    int w = PlaneW(p), h = PlaneH(p);
                    for (int y = 0; y < h; y++) _whole!.Planes![p].AsSpan(y * w, w).CopyTo(o.Row(p, y, w));
                }
                ReleaseFrame();
                Send(0, o);
                break;
            }
            ReleaseFrame();
            if (tries == 2 || tries == 1 && f.RepeatPict == 0) break;
        }
        Graph.Recycle(f);
    }
}
