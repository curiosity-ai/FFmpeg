// Port of libavfilter/vf_fieldmatch.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class FieldMatchFilter : QueueFilter
{
    private const int P = 0, C = 1, N = 2, B = 3, U = 4;
    private static ReadOnlySpan<byte> Same => [P, C, N, B, U];
    private static ReadOnlySpan<byte> Other => [N, C, P, U, B];

    private bool _ppsrc, _chroma, _mchroma;
    private int _mode, _combMatch, _debug, _cthresh, _blockX, _blockY, _combPel, _bytes, _pitchY, _pitchUv;
    private long _scThresh, _lastN, _lastScDiff, _lastPts = FFConst.NoPts;
    private readonly bool[] _got = new bool[2], _eof = new bool[2], _flushed = new bool[2];
    private readonly long[] _eofPts = new long[2];
    /// <summary>Previous, current and next frame of each input.</summary>
    private readonly Frame?[][] _frames = [new Frame?[3], new Frame?[3]];
    private readonly byte[][] _map = new byte[3][], _mask = new byte[3][];
    private byte[] _diff = [];
    private int[] _blocks = [], _counts = [];
    private readonly Frame?[] _gen = new Frame?[5];
    private readonly int[] _combs = new int[5];

    protected internal override void Init()
    {
        (_ppsrc, _chroma, _mchroma) = (Options.B("ppsrc"), Options.B("chroma"), Options.B("mchroma"));
        (_mode, _combMatch, _debug, _cthresh) = (Options.I("mode"), Options.I("combmatch"), Options.I("combdbg"), Options.I("cthresh"));
        (_blockX, _blockY, _combPel) = (Options.I("blockx"), Options.I("blocky"), Options.I("combpel"));
        SetInputs(_ppsrc ? 2 : 1);
        if ((_blockX & _blockX - 1) != 0 || (_blockY & _blockY - 1) != 0) throw Invalid("blockx and blocky settings must be power of two");
        if (_combPel > _blockX * _blockY) throw Invalid("Combed pixel should not be larger than blockx x blocky");
    }

    protected internal override void QueryFormats()
    {
        var f = List("fieldmatch.pix_fmts");
        if (!_ppsrc)
        {
            SetFormats(f);
            return;
        }
        In.In.Formats = ValueSet<int>.Of(f);
        Inputs[1]!.In.Formats = Out.Out.Formats = ValueSet<int>.Of(List("fieldmatch.unproc_pix_fmts"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int w = In.Width, h = In.Height;
        if (h <= _blockY / 2 || PlaneH(1) < 4) throw Invalid($"{w}x{h} video is too small");
        _scThresh = (long)(w * h * 255.0 * Options.D("scthresh") / 100.0);
        for (int p = 0; p < 3; p++) (_map[p], _mask[p]) = (new byte[PlaneW(p) * PlaneH(p)], new byte[PlaneW(p) * PlaneH(p)]);
        (_pitchY, _pitchUv) = ((w + 15) & ~15, ((w >> 1) + 15) & ~15);
        _diff = new byte[(h / 2 + 4) * _pitchY];
        _blocks = new int[((w + _blockX / 2) / _blockX + 1) * ((h + _blockY / 2) / _blockY + 1) * 4];
        _counts = new int[w / (_blockX / 2) + 1];
        var s = Inputs[_ppsrc ? 1 : 0]!;
        _bytes = (s.Desc.Comp[0].Depth + 7) / 8;
        (o.TimeBase, o.Sar, o.FrameRate, o.Width, o.Height) = (s.TimeBase, s.Sar, s.FrameRate, s.Width, s.Height);
    }

    private static long LumaDiff(Frame a, Frame b)
    {
        long sum = 0;
        for (int y = 0; y < a.Height; y++) sum += (long)Pix.Sad(a.Row(0, y, a.Width), b.Row(0, y, a.Width), false);
        return sum;
    }

    // ----- combing -----

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(ReadOnlySpan<byte> s, int i) => Vector256.WidenLower(Vector128.Create(s.Slice(i, 16)).ToVector256()).AsInt16();

    /// <summary>Marks combed samples of a row; a missing neighbour on one side is given as an empty span.</summary>
    private static void MarkRow(ReadOnlySpan<byte> s, ReadOnlySpan<byte> above, ReadOnlySpan<byte> below, ReadOnlySpan<byte> m2, ReadOnlySpan<byte> m1, ReadOnlySpan<byte> p1, ReadOnlySpan<byte> p2, Span<byte> d, int thresh)
    {
        if (above.IsEmpty) above = below;
        if (below.IsEmpty) below = above;
        int x = 0, n = d.Length;
        var (t, t6) = (Vector256.Create((short)thresh), Vector256.Create((short)(6 * thresh)));
        for (; x <= n - 16; x += 16)
        {
            var c = W(s, x);
            var hit = Vector256.GreaterThan(Vector256.Abs(c - W(above, x)), t) & Vector256.GreaterThan(Vector256.Abs(c - W(below, x)), t);
            if (hit == Vector256<short>.Zero) continue;
            var a = W(m1, x) + W(p1, x);
            hit &= Vector256.GreaterThan(Vector256.Abs((c << 2) - (a + a + a) + W(m2, x) + W(p2, x)), t6);
            Vector128.Narrow(hit.GetLower(), hit.GetUpper()).AsByte().CopyTo(d[x..]);
        }
        for (; x < n; x++)
            if (Math.Abs(s[x] - above[x]) > thresh && Math.Abs(s[x] - below[x]) > thresh && Math.Abs(4 * s[x] - 3 * (m1[x] + p1[x]) + m2[x] + p2[x]) > 6 * thresh) d[x] = 255;
    }

    private static bool Around(ReadOnlySpan<byte> m, int x, int w)
    {
        for (int y = -1; y < 2; y++)
            for (int i = -1; i < 2; i++)
                if ((y != 0 || i != 0) && m[x + y * w + i] == 255) return true;
        return false;
    }

    private void MarkChroma()
    {
        int hs = In.Desc.Log2ChromaW, vs = In.Desc.Log2ChromaH, w = PlaneW(1), h = PlaneH(1), lw = In.Width;
        ReadOnlySpan<byte> u = _mask[1], v = _mask[2];
        for (int y = 1; y < h - 1; y++)
        {
            if (u.Slice(y * w, w).IndexOf((byte)255) < 0 && v.Slice(y * w, w).IndexOf((byte)255) < 0) continue;
            int row = ((y << vs) - (vs != 0 ? y & 1 : 0)) * lw;
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if ((v[i] != 255 || !Around(v, i, w)) && (u[i] != 255 || !Around(u, i, w))) continue;
                for (int k = 0; k < (1 << vs) + (vs != 0 ? 1 : 0); k++) _mask[0].AsSpan(row + k * lw + (x << hs), 1 << hs).Fill(255);
            }
        }
    }

    private int CombedScore(Frame f)
    {
        for (int p = 0; p < (_chroma ? 3 : 1); p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            var m = _mask[p].AsSpan();
            if (_cthresh < 0)
            {
                m.Fill(255);
                continue;
            }
            m.Clear();
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> R(int i) => f.Row(p, i, w);
                int m2 = y < 2 ? y + 2 : y - 2, m1 = y == 0 ? 1 : y - 1, p1 = y == h - 1 ? y - 1 : y + 1, p2 = y >= h - 2 ? y - 2 : y + 2;
                MarkRow(R(y), y == 0 ? default : R(y - 1), y == h - 1 ? default : R(y + 1), R(m2), R(m1), R(p1), R(p2), m.Slice(y * w, w), _cthresh);
            }
        }
        if (_chroma) MarkChroma();
        return MaxBlock();
    }

    /// <summary>The largest number of samples in a block, whose upper and lower neighbours are combed as well.</summary>
    private int MaxBlock()
    {
        int w = In.Width, h = In.Height, xh = _blockX / 2, yh = _blockY / 2, stride = ((w + xh) / _blockX + 1) * 4, max = 0;
        ReadOnlySpan<byte> m = _mask[0];
        Array.Clear(_blocks);
        for (int y0 = 0; y0 < h - 1; y0 += yh)
        {
            Array.Clear(_counts);
            bool any = false;
            for (int y = Math.Max(y0, 1); y < Math.Min(y0 + yh, h - 1); y++)
            {
                ReadOnlySpan<byte> a = m.Slice((y - 1) * w, w), b = m.Slice(y * w, w), c = m.Slice((y + 1) * w, w);
                int x = 0;
                for (; x <= w - 32; x += 32)
                {
                    uint bits = (Vector256.Create(a.Slice(x, 32)) & Vector256.Create(b.Slice(x, 32)) & Vector256.Create(c.Slice(x, 32))).ExtractMostSignificantBits();
                    if (bits == 0) continue;
                    any = true;
                    if (xh >= 32) _counts[x / xh] += BitOperations.PopCount(bits);
                    else for (int i = 0; i < 32; i += xh) _counts[(x + i) / xh] += BitOperations.PopCount(bits >> i & (1u << xh) - 1);
                }
                for (; x < w; x++)
                    if ((a[x] & b[x] & c[x]) != 0)
                    {
                        any = true;
                        _counts[x / xh]++;
                    }
            }
            if (!any) continue;
            int t1 = y0 / _blockY * stride, t2 = (y0 + yh) / _blockY * stride;
            for (int i = 0; i < _counts.Length; i++)
            {
                int v = _counts[i], b1 = i / 2 * 4, b2 = (i + 1) / 2 * 4;
                if (v == 0) continue;
                _blocks[t1 + b1] += v;
                _blocks[t1 + b2 + 1] += v;
                _blocks[t2 + b1 + 2] += v;
                _blocks[t2 + b2 + 3] += v;
            }
        }
        foreach (int v in _blocks) max = Math.Max(max, v);
        return max;
    }

    // ----- field comparison -----

    /// <summary>
    /// build_diff_map: how much the lines of one parity differ. The rows of the difference buffer overlap for 4:4:4 chroma because C computes their
    /// distance from half of the luma width; the results depend on it.
    /// </summary>
    private void DiffMap(Frame a, int ya, Frame b, int yb, int p, Span<byte> map, int w, int h)
    {
        int pitch = p != 0 ? _pitchUv : _pitchY;
        var t = _diff.AsSpan();
        for (int y = 0; y < h >> 1; y++)
        {
            ReadOnlySpan<byte> r = a.Row(p, ya + 2 * (y - 1), w), s = b.Row(p, yb + 2 * (y - 1), w);
            var d = t.Slice(y * pitch, w);
            int x = 0;
            for (; x <= w - 32; x += 32) RowOps.AbsDiff(RowOps.V<byte>(r, x), RowOps.V<byte>(s, x)).CopyTo(d[x..]);
            for (; x < w; x++) d[x] = (byte)Math.Abs(r[x] - s[x]);
        }
        for (int y = 2; y < h - 2; y += 2)
        {
            int dp = y / 2 * pitch;
            var d = map.Slice((y - 2) * w, w);
            int x = 1;
            for (; x + 32 < w; x += 32)
            {
                if (!Vector256.GreaterThanAny(Vector256.Create<byte>(t.Slice(dp + x, 32)), Vector256.Create((byte)3))) continue;
                // the rare case that needs samples farther away
                for (uint left = Classify32(t.Slice(dp - pitch + x - 1), pitch, d.Slice(x, 32)); left != 0; left &= left - 1)
                {
                    int k = x + BitOperations.TrailingZeroCount(left);
                    d[k] = 0;
                    Classify(t, dp + k, pitch, t[dp + k], k, y, w, h, ref d[k]);
                }
            }
            for (; x < w - 1; x++)
            {
                int i = dp + x, diff = t[i];
                if (diff > 3) Classify(t, i, pitch, diff, x, y, w, h, ref d[x]);
            }
        }
    }

    /// <summary>32 classes; the span starts above and to the left of the first sample. Returns a bit for each sample whose class is not known yet.</summary>
    private static uint Classify32(ReadOnlySpan<byte> t, int pitch, Span<byte> d)
    {
        ReadOnlySpan<byte> above = t[..34], row = t.Slice(pitch, 34), below = t.Slice(2 * pitch, 34);
        Vector256<byte> a0 = RowOps.V<byte>(above, 0), a1 = RowOps.V<byte>(above, 1), a2 = RowOps.V<byte>(above, 2), b0 = RowOps.V<byte>(row, 0), b1 = RowOps.V<byte>(row, 1), b2 = RowOps.V<byte>(row, 2);
        Vector256<byte> c0 = RowOps.V<byte>(below, 0), c1 = RowOps.V<byte>(below, 1), c2 = RowOps.V<byte>(below, 2);
        Vector256<byte> low = Vector256.Create((byte)4), high = Vector256.Create((byte)20), one = Vector256<byte>.One;
        // each comparison counts as -1
        var count = Over(a0, low) + Over(a1, low) + Over(a2, low) + Over(b0, low) + Over(b1, low) + Over(b2, low) + Over(c0, low) + Over(c1, low) + Over(c2, low);
        var some = Over(b1, low) & Over(Vector256<byte>.Zero - count, Vector256.Create((byte)2));
        Vector256<byte> up = Over(a0, high) + Over(a1, high) + Over(a2, high), down = Over(c0, high) + Over(c1, high) + Over(c2, high);
        count = up + down + Over(b0, high) + Over(b1, high) + Over(b2, high);
        var many = some & Over(b1, high) & Over(Vector256<byte>.Zero - count, Vector256.Create((byte)4));
        var both = ~(Vector256.Equals(up, Vector256<byte>.Zero) | Vector256.Equals(down, Vector256<byte>.Zero));
        (some & one | many & both & (one << 1)).CopyTo(d);
        return (many & ~both).ExtractMostSignificantBits();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<byte> Over(Vector256<byte> v, Vector256<byte> least) => Vector256.Equals(Vector256.Max(v, least), v);
    }

    private static void Classify(ReadOnlySpan<byte> t, int i, int pitch, int diff, int x, int y, int w, int h, ref byte d)
    {
        int count = 0;
        for (int u = i - 1; u < i + 2 && count < 2; u++) count += (t[u - pitch] > 3 ? 1 : 0) + (t[u] > 3 ? 1 : 0) + (t[u + pitch] > 3 ? 1 : 0);
        if (count <= 1) return;
        d = 1;
        if (diff <= 19) return;
        bool upper = false, lower = false, upper2 = false, lower2 = false;
        count = 0;
        for (int u = i - 1; u < i + 2 && count < 6; u++)
        {
            if (t[u - pitch] > 19)
            {
                count++;
                upper = true;
            }
            if (t[u] > 19) count++;
            if (t[u + pitch] > 19)
            {
                count++;
                lower = true;
            }
        }
        if (count <= 3) return;
        if (upper && lower)
        {
            d |= 2;
            return;
        }
        for (int u = i - x + Math.Max(x - 4, 0); u < i - x + Math.Min(x + 5, w); u++)
        {
            if (y != 2 && t[u - 2 * pitch] > 19) upper2 = true;
            if (t[u - pitch] > 19) upper = true;
            if (t[u + pitch] > 19) lower = true;
            if (y != h - 4 && t[u + 2 * pitch] > 19) lower2 = true;
        }
        if (upper && (lower || upper2) || lower && (upper || lower2)) d |= 2;
        else if (count > 5) d |= 4;
    }

    private Frame Select(int match) => _frames[0][match is P or B ? 0 : match is N or U ? 2 : 1]!;

    private int Compare(int match1, int match2, int field)
    {
        ulong pc = 0, pm = 0, pml = 0, nc = 0, nm = 0, nml = 0;
        var src = _frames[0][1]!;
        Frame prev = Select(match1), next = Select(match2);
        for (int p = 0; p < (_mchroma ? 3 : 1); p++)
        {
            int w = PlaneW(p), h = PlaneH(p), vs = p != 0 ? In.Desc.Log2ChromaH : 0, y0 = Options.I("y0") >> vs, y1 = Options.I("y1") >> vs, startX = p == 0 ? 8 : 8 >> In.Desc.Log2ChromaW;
            int b1 = match1 < 3 ? 2 - field : 1 + field, b2 = match2 < 3 ? 2 - field : 1 + field;
            var map = _map[p].AsSpan();
            map.Clear();
            if (match1 >= 3 == (field == 1)) DiffMap(prev, b1, next, b2, p, map[(b1 * w)..], w, h);
            else DiffMap(prev, b1 + 2, next, b2 + 2, p, map[((b1 + 2) * w)..], w, h);
            // sums of a plane: unsigned, enough for 22 million samples in every other line
            Vector256<int> pcs = default, pms = default, pmls = default, ncs = default, nms = default, nmls = default;
            for (int y = 2; y < h - 1 - b1; y += 2)
            {
                if (y0 != y1 && y >= y0 && y <= y1) continue;
                int r = y - 2 + b1, q = y - 2 + b2;
                ReadOnlySpan<byte> m0 = map.Slice(r * w, w), m1 = map.Slice((r + 2) * w, w);
                ReadOnlySpan<byte> sp = src.Row(p, r - 1, w), sc = src.Row(p, r + 1, w), sn = src.Row(p, r + 3, w);
                ReadOnlySpan<byte> pp = prev.Row(p, r, w), pn = prev.Row(p, r + 2, w), np = next.Row(p, q, w), nn = next.Row(p, q + 2, w);
                int x = startX;
                for (; x <= w - startX - 16; x += 16)
                {
                    var mark = Vector128.Create(m0.Slice(x, 16)) | Vector128.Create(m1.Slice(x, 16));
                    if (mark == Vector128<byte>.Zero) continue;
                    var m = Vector256.WidenLower(mark.ToVector256()).AsInt16();
                    var t = W(sp, x) + (W(sc, x) << 2) + W(sn, x);
                    Vector256<short> a = W(pp, x) + W(pn, x), b = W(np, x) + W(nn, x);
                    a = Vector256.Abs(a + a + a - t);
                    b = Vector256.Abs(b + b + b - t);
                    Vector256<short> bit0 = Bit(m, 1), bit1 = Bit(m, 2), bit2 = Bit(m, 4), t23 = Vector256.Create((short)23), t42 = Vector256.Create((short)42);
                    pcs += Total(a & bit0 & Vector256.GreaterThan(a, t23));
                    ncs += Total(b & bit0 & Vector256.GreaterThan(b, t23));
                    a &= Vector256.GreaterThan(a, t42);
                    b &= Vector256.GreaterThan(b, t42);
                    pms += Total(a & bit1);
                    pmls += Total(a & bit2);
                    nms += Total(b & bit1);
                    nmls += Total(b & bit2);
                }
                for (; x < w - startX; x++)
                {
                    int m = m0[x] | m1[x];
                    if (m == 0) continue;
                    int t1 = sp[x] + (sc[x] << 2) + sn[x], a = Math.Abs(3 * (pp[x] + pn[x]) - t1), b = Math.Abs(3 * (np[x] + nn[x]) - t1);
                    if (a > 23 && (m & 1) != 0) pc += (uint)a;
                    if (a > 42)
                    {
                        if ((m & 2) != 0) pm += (uint)a;
                        if ((m & 4) != 0) pml += (uint)a;
                    }
                    if (b > 23 && (m & 1) != 0) nc += (uint)b;
                    if (b > 42)
                    {
                        if ((m & 2) != 0) nm += (uint)b;
                        if ((m & 4) != 0) nml += (uint)b;
                    }
                }
            }
            pc += Sum(pcs);
            pm += Sum(pms);
            pml += Sum(pmls);
            nc += Sum(ncs);
            nm += Sum(nms);
            nml += Sum(nmls);
        }
        if (pm < 500 && nm < 500 && (pml >= 500 || nml >= 500) && Math.Max(pml, nml) > 3 * Math.Min(pml, nml)) (pm, nm) = (pml, nml);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Bit(Vector256<short> m, short bit) => Vector256.Equals(m & Vector256.Create(bit), Vector256.Create(bit));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Total(Vector256<short> v) => Pix.MulAdd(v, Vector256<short>.One);
        static ulong Sum(Vector256<int> v)
        {
            var (l, h) = Vector256.Widen(v.AsUInt32());
            return Vector256.Sum(l + h);
        }
        static int Norm(ulong v) => (int)((long)v / 6f + 0.5f);
        int norm1 = Norm(pc), norm2 = Norm(nc), mtn1 = Norm(pm), mtn2 = Norm(nm);
        float c1 = (float)Math.Max(norm1, norm2) / Math.Max(Math.Min(norm1, norm2), 1), c2 = (float)Math.Max(mtn1, mtn2) / Math.Max(Math.Min(mtn1, mtn2), 1), mr = (float)Math.Max(mtn1, mtn2) / Math.Max(Math.Max(norm1, norm2), 1);
        bool motion = (mtn1 >= 500 || mtn2 >= 500) && (mtn1 * 2 < mtn2 || mtn2 * 2 < mtn1)
            || (mtn1 >= 1000 || mtn2 >= 1000) && (mtn1 * 3 < mtn2 * 2 || mtn2 * 3 < mtn1 * 2)
            || (mtn1 >= 2000 || mtn2 >= 2000) && (mtn1 * 5 < mtn2 * 4 || mtn2 * 5 < mtn1 * 4)
            || (mtn1 >= 4000 || mtn2 >= 4000) && c2 > c1
            || mr > 0.005 && Math.Max(mtn1, mtn2) > 150 && (mtn1 * 2 < mtn2 || mtn2 * 2 < mtn1);
        return motion ? mtn1 > mtn2 ? match2 : match1 : norm1 > norm2 ? match2 : match1;
    }

    // ----- output -----

    private Frame Weave(int match, int field, int input)
    {
        var f = _frames[input];
        var src = f[1]!;
        if (match == C) return Clone(src);
        var link = input == 1 ? Out : In;
        var o = NewVideo(link);
        o.CopyProps(src);
        bool own = match is P or N;
        CopyField(o, src, own ? 1 - field : field, link);
        CopyField(o, match is P or B ? f[0]! : f[2]!, own ? field : 1 - field, link);
        return o;
    }

    private void CopyField(Frame d, Frame s, int field, Link l)
    {
        for (int p = 0; p < l.Desc.PlaneCount; p++)
        {
            int n = PlaneW(l, p) * _bytes, h = PlaneH(l, p);
            for (int y = field; y < h; y += 2) s.Row(p, y, n).CopyTo(d.Row(p, y, n));
        }
    }

    private long _sent;

    private int Check(int m1, int m2, int field)
    {
        for (int i = 0; i < 2; i++)
        {
            int m = i == 0 ? m1 : m2;
            if (_combs[m] < 0) _combs[m] = CombedScore(_gen[m] ??= Weave(m, field, 0));
        }
        int a = _combs[m1], b = _combs[m2];
        return (b * 3 < a || b * 2 < a && a > _combPel) && Math.Abs(b - a) >= 30 && b < _combPel ? m2 : m1;
    }

    private void Input(int pad, Frame? f)
    {
        var w = _frames[pad];
        if (w[0] is { } old && old != w[1]) Graph.Recycle(old);
        w[0] = w[1];
        w[1] = w[2];
        if (f is not null) w[2] = f;
        w[0] ??= w[1];
        if (w[0] is null) return;
        _got[pad] = true;
        if (!_got[0] || _ppsrc && !_got[1]) return;
        _got[0] = _got[1] = false;

        Frame prv = _frames[0][0]!, src = _frames[0][1]!, nxt = _frames[0][2]!;
        int opt = Options.I("order"), order = opt != -1 ? opt : (src.Flags & FrameFlags.Interlaced) == 0 || (src.Flags & FrameFlags.TopFieldFirst) != 0 ? 1 : 0;
        int field = Options.I("field") is not -1 and var o ? o : order;
        var fxo = field != order ? Other : Same;
        _combs.AsSpan().Fill(-1);
        if (_debug != 0)
        {
            for (int i = 0; i < 5 && (i <= N || _debug != 1); i++) _combs[i] = CombedScore(_gen[i] = Weave(i, field, 0));
            if (WantInfo) Info($"COMBS: {_combs[0],3} {_combs[1],3} {_combs[2],3} {_combs[3],3} {_combs[4],3}");
        }
        else _gen[C] = Clone(src);

        int match = Compare(fxo[C], fxo[P], field);
        if (_mode >= 4) match = Compare(match, fxo[N], field);
        bool sc = false;
        if (_combMatch == 1)
        {
            if (_lastN == Out.FrameCount - 1) sc = _lastScDiff > _scThresh;
            else sc = LumaDiff(prv, src) > _scThresh;
            if (!sc)
            {
                _lastN = Out.FrameCount;
                _lastScDiff = LumaDiff(src, nxt);
                sc = _lastScDiff > _scThresh;
            }
        }
        if (_combMatch == 2 || sc)
            switch (_mode)
            {
                case 0 or 4: match = Check(match, match == fxo[P] ? fxo[C] : fxo[P], field); break;
                case 1: match = Check(match, fxo[N], field); break;
                case 2: match = Check(match, fxo[U], field); break;
                case 3:
                    match = Check(match, fxo[N], field);
                    match = Check(match, fxo[U], field);
                    match = Check(match, fxo[B], field);
                    break;
                default:
                    match = Check(match, fxo[U], field);
                    match = Check(match, fxo[B], field);
                    break;
            }
        bool interlaced = _combs[match] >= _combPel;
        if (interlaced && _combMatch == 2) match = C;
        Frame dst;
        if (_ppsrc) dst = Weave(match, field, 1);
        else
        {
            dst = _gen[match] ?? Weave(match, field, 0);
            _gen[match] = null;
        }
        if (interlaced)
            Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] Frame #{_sent} at {TimeString(src.Pts, Inputs[pad]!.TimeBase)} is still interlaced");
        _sent++;
        if (interlaced) dst.Flags = field != 0 ? dst.Flags | FrameFlags.Interlaced | FrameFlags.TopFieldFirst : (dst.Flags | FrameFlags.Interlaced) & ~FrameFlags.TopFieldFirst;
        else dst.Flags &= ~FrameFlags.Interlaced;
        for (int i = 0; i < 5; i++)
        {
            if (_gen[i] is { } g) Graph.Recycle(g);
            _gen[i] = null;
        }
        _lastPts = Math.Max(_lastPts, dst.Pts);
        Send(0, dst);
    }

    private static long SatAdd(long a, long b)
    {
        var s = (Int128)a + b;
        return s > long.MaxValue ? long.MaxValue : s < long.MinValue ? long.MinValue : (long)s;
    }

    private long EndPts2(int pad)
    {
        long pts = _eofPts[pad], none = FFConst.NoPts;
        if (!_ppsrc) return pts;
        bool waiting = _got[1], done = _flushed[1] && !waiting;
        long clean = done ? _eofPts[1] : none, end = none, min = none;
        if (Out.FrameCount == 0) return done ? clean : pts;
        if (_lastPts != none) min = SatAdd(_lastPts, 1);
        if (clean != none && clean >= min) return clean;
        if (_frames[1][waiting ? 0 : 1] is { } last && last.Pts != none && last.Duration > 0) end = SatAdd(last.Pts, last.Duration);
        if (_frames[1][waiting ? 1 : 2] is { } next && next.Pts != none && next.Pts >= min) end = end == none ? next.Pts : Math.Min(end, next.Pts);
        if (end != none) return Math.Max(end, min);
        if (done && _eof[0]) pts = _eofPts[0];
        return Math.Max(pts, min);
    }

    private bool Finished()
    {
        for (int i = 0; i < Inputs.Length; i++)
            if (_flushed[i] && !_got[i])
            {
                SendEof(0, EndPts2(i));
                return true;
            }
        return false;
    }

    protected override bool Step()
    {
        bool progress = false;
        if (Finished()) return false;
        for (int i = 0; i < Inputs.Length; i++)
            if (!_got[i] && !_eof[i] && HasFrame(i))
            {
                Input(i, Take(i));
                progress = true;
            }
        if (Finished()) return false;
        for (int i = 0; i < Inputs.Length; i++)
        {
            if (!_eof[i] && Ended(i))
            {
                (_eof[i], _eofPts[i]) = (true, Rescale(EndPts(i), Inputs[i]!.TimeBase, Out.TimeBase));
                progress = true;
            }
            if (!_eof[i] || _got[i]) continue;
            if (_flushed[i])
            {
                SendEof(0, EndPts2(i));
                return false;
            }
            Input(i, null);
            _flushed[i] = true;
            progress = true;
        }
        return progress;
    }

    protected override bool Wants(int pad) => !_got[pad] && !_eof[pad];

    public override void Dispose()
    {
        base.Dispose();
        foreach (var w in _frames)
            for (int i = 0; i < 3; i++) if (w[i] is { } f && Array.IndexOf(w, f) == i) f.Dispose();
        foreach (var g in _gen) g?.Dispose();
    }
}
