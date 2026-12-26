// Port of libavfilter/vf_latticepal.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterColorFinal()
    {
        Add("latticepal", static () => new LatticePalFilter());
        RegisterColorEnd2();
    }

    static partial void RegisterColorEnd2();
}

/// <summary>Converts RGB to PAL8 with colors on a checkerboard lattice. Colors are vectors of R, G, B, A; without alpha the last element is always 0.</summary>
public sealed class LatticePalFilter : VideoFilter
{
    private struct Entry
    {
        /// <summary>8-bit components.</summary>
        public Vector128<int> Value;
        public uint Lattice;
        public int Position, Nearest, Distance;
        public long Count;
        public bool Alive;
    }

    private const int BlueShift = 6, BlueSize = 1 << BlueShift, BlueArea = BlueSize * BlueSize, BlueMask = BlueSize - 1, BlueRadius = 7;
    private const int Bayer = 1, BlueNoise = 2, FloydSteinberg = 3, Full = 1, Residual = 2, Batched = 3;

    private static ReadOnlySpan<byte> Dither73 =>
    [
        0, 55, 14, 68, 3, 58, 17, 72, 37, 18, 50, 32, 40, 22, 54, 35, 9, 64, 5, 59, 13, 67, 8, 63, 46, 27, 41, 23, 49, 31, 44, 26,
        2, 57, 16, 71, 1, 56, 15, 70, 39, 21, 52, 34, 38, 19, 51, 33, 11, 66, 7, 62, 10, 65, 6, 60, 48, 30, 43, 25, 47, 29, 42, 24,
    ];

    private int _density, _dither, _refine, _max, _dim, _gap, _step, _used, _live, _touchedCount, _heapCount;
    private int _ro, _go, _bo, _ao;
    private bool _alpha, _fourth;
    private Vector128<byte> _order;
    private Vector128<int> _weights;
    private Vector128<float> _scale, _limit;
    private readonly byte[] _value = new byte[256];
    private Vector128<int>[] _pattern = [];
    private readonly Vector128<int>[][] _errors = [[], []];
    private int[] _cell = [], _positions = [], _liveList = [], _liveIndex = [], _touched = new int[1024];
    /// <summary>The first two and the last two components of the live colors.</summary>
    private int[] _first = [], _second = [];
    private int[] _planes = [];
    private Entry[] _list = new Entry[512];
    private (long Impact, int Index)[] _heap = new (long, int)[1024];
    private readonly uint[] _previous = new uint[256], _palette = new uint[256];

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of(FormatLists.Of(Rgb24, Bgr24, Rgba, Bgra, Argb, Abgr, Rgb0, Bgr0, _0rgb, _0bgr));
        Out.Out.Formats = ValueSet<int>.Of(FormatLists.Of(Pal8));
    }

    protected internal override void ConfigureInput(Link l)
    {
        (_density, _dither, _refine, _max, _alpha) = (Options.I("density"), Options.I("dither"), Options.I("refine"), Options.I("max_colors"), Options.B("alpha"));
        var c = l.Desc.Comp;
        (_step, _ro, _go, _bo) = (c[0].Step, c[0].Offset, c[1].Offset, c[2].Offset);
        _ao = c.Length == 4 && l.Desc.Has(PixFmtFlags.Alpha) ? c[3].Offset : -1;
        if (_alpha && _density > 64) throw Invalid("density is limited to 64 when the alpha channel is quantized");
        float scale = _density / 255f;
        _scale = Vector128.Create(scale, scale, scale, _alpha ? scale : 0);
        _limit = Vector128.Create((float)_density);
        _gap = 255;
        for (int i = 0; i <= _density; i++)
        {
            _value[i] = (byte)Round(i * 255f / _density);
            if (i > 0) _gap = Math.Min(_gap, _value[i] - _value[i - 1]);
        }
        _previous.AsSpan().Fill(0xff000000);
        _dim = _density + 1;
        // everything but an opaque alpha value that the input does not have can come from one shuffle
        _fourth = !_alpha || _ao >= 0;
        const byte no = 0x80;
        _order = Vector128.Create((byte)_ro, no, no, no, (byte)_go, no, no, no, (byte)_bo, no, no, no, _alpha && _ao >= 0 ? (byte)_ao : no, no, no, no);
        _weights = _alpha ? Vector128.Create(_dim * _dim * _dim, _dim * _dim, _dim, 1) : Vector128.Create(_dim * _dim, _dim, 1, 0);
        _cell = new int[_alpha ? _dim * _dim * _dim * _dim : _dim * _dim * _dim];
        _positions = new int[l.Width * l.Height];
        if (_dither == Bayer) SetBayer();
        else if (_dither == BlueNoise) SetBlueNoise();
        SplitPattern();
        for (int i = 0; i < 2; i++) _errors[i] = new Vector128<int>[l.Width + 2];
    }

    private void SetBayer()
    {
        float amp = 2f * 255f / _density;
        int At(int y, int x) => Round(((Dither73[(y & 7) << 3 | x & 7] + 0.5f) / 64f - 0.5f) * amp);
        _pattern = new Vector128<int>[64];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++) _pattern[y << 3 | x] = Vector128.Create(At(y, x), At(y, x + 1), At(y ^ 7, x), _alpha ? At(y ^ 7, x + 1) : 0);
    }

    private void SetBlueNoise()
    {
        const int size = 2 * BlueRadius + 1;
        float step = 255f / _density;
        var kernel = new float[size * size];
        for (int y = -BlueRadius; y <= BlueRadius; y++)
            for (int x = -BlueRadius; x <= BlueRadius; x++) kernel[(y + BlueRadius) * size + x + BlueRadius] = MathF.Exp(-(x * x + y * y) / (2 * 1.5f * 1.5f));
        var rank = new int[4][];
        for (int p = 0; p < 4; p++) rank[p] = p < 3 || _alpha ? RankCells(kernel, new Lfg((uint)(0xB1DE + p))) : new int[BlueArea];
        _pattern = new Vector128<int>[BlueArea];
        for (int i = 0; i < BlueArea; i++)
        {
            float a = (rank[0][i] + 0.5f) / BlueArea, b = (rank[1][i] + 0.5f) / BlueArea, c = (rank[2][i] + 0.5f) / BlueArea, d = (rank[3][i] + 0.5f) / BlueArea;
            _pattern[i] = Vector128.Create(Round(step * (a + b - 1f)), Round(step * (a - b)), Round(_alpha ? step * (c + d - 1f) : step * (2f * c - 1f)), _alpha ? Round(step * (c - d)) : 0);
        }
    }

    /// <summary>vc_generate: a void-and-cluster rank matrix.</summary>
    private static int[] RankCells(float[] kernel, Lfg random)
    {
        const int first = BlueArea / 10;
        var bits = new bool[BlueArea];
        var energy = new float[BlueArea];
        var rank = new int[BlueArea];
        for (int placed = 0; placed < first;)
        {
            int p = (int)(random.Next() & BlueArea - 1);
            if (bits[p]) continue;
            Flip(energy, bits, p);
            placed++;
        }
        for (int i = 0; i < BlueArea * 8; i++)
        {
            int p = Extreme(energy, bits, true);
            Flip(energy, bits, p);
            int q = Extreme(energy, bits, false);
            Flip(energy, bits, q);
            if (p == q) break;
        }
        var b1 = (bool[])bits.Clone();
        var e1 = (float[])energy.Clone();
        for (int r = first - 1; r >= 0; r--)
        {
            int p = Extreme(e1, b1, true);
            Flip(e1, b1, p);
            rank[p] = r;
        }
        for (int r = first; r < BlueArea; r++)
        {
            int p = Extreme(energy, bits, false);
            Flip(energy, bits, p);
            rank[p] = r;
        }
        return rank;

        void Flip(float[] e, bool[] b, int p)
        {
            b[p] = !b[p];
            float sign = b[p] ? 1f : -1f;
            int px = p & BlueMask, py = p >> BlueShift;
            for (int y = 0; y <= 2 * BlueRadius; y++)
                for (int x = 0; x <= 2 * BlueRadius; x++)
                    e[(py + y - BlueRadius & BlueMask) << BlueShift | px + x - BlueRadius & BlueMask] += sign * kernel[y * (2 * BlueRadius + 1) + x];
        }

        // the tightest cluster of the set cells or the largest void of the others
        static int Extreme(float[] e, bool[] b, bool set)
        {
            int best = -1;
            for (int i = 0; i < BlueArea; i++)
                if (b[i] == set && (best < 0 || (set ? e[i] > e[best] : e[i] < e[best]))) best = i;
            return best;
        }
    }

    /// <summary>quant_dn: the nearest point whose coordinates have an even sum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> Quantize(Vector128<int> px)
    {
        var u = Vector128.Min(Vector128.Max(Vector128.ConvertToSingle(px) * _scale, Vector128<float>.Zero), _limit);
        var r = Vector128.Round(u);
        var f = Vector128.ConvertToInt32(r);
        return (Vector128.Sum(f) & 1) != 0 ? Reround(f, u - r) : f;
    }

    private Vector128<int> Reround(Vector128<int> f, Vector128<float> d)
    {
        var a = Vector128.Abs(d);
        int k = 0;
        for (int i = 1; i < 4; i++) if (a.GetElement(i) > a.GetElement(k)) k = i;
        int dir = d.GetElement(k) >= 0f ? 1 : -1, v = f.GetElement(k);
        if (v + dir < 0 || v + dir > _density) dir = -dir;
        return f.WithElement(k, v + dir);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PositionOf(Vector128<int> f)
    {
        int p = (f.ToScalar() * _dim + f.GetElement(1)) * _dim + f.GetElement(2);
        return _alpha ? p * _dim + f.GetElement(3) : p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> ValueOf(Vector128<int> f) =>
        Vector128.Create(_value[(byte)f.ToScalar()], _value[(byte)f.GetElement(1)], _value[(byte)f.GetElement(2)], _alpha ? _value[(byte)f.GetElement(3)] : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Distance(Vector128<int> a, Vector128<int> b)
    {
        var d = a - b;
        if (Sse2.IsSupported) return Vector128.Sum(Sse2.MultiplyAddAdjacent(d.AsInt16() & Vector128.Create(0xffff).AsInt16(), d.AsInt16()));
        return Vector128.Sum(d * d);
    }

    /// <summary>color_inc: accounts one pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Count(int position, Vector128<int> f, Vector128<int> value)
    {
        int i = _cell[position];
        if (i == 0) i = AddColor(position, f, value);
        _list[i - 1].Count++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int AddColor(int position, Vector128<int> f, Vector128<int> value)
    {
        if (_used == _list.Length) Array.Resize(ref _list, 2 * _used);
        _list[_used] = new() { Position = position, Value = value, Lattice = Pack(f), Alive = true };
        return _cell[position] = ++_used;
    }

    private static uint Pack(Vector128<int> f) => (uint)(f.ToScalar() | f.GetElement(1) << 8 | f.GetElement(2) << 16 | f.GetElement(3) << 24);

    /// <summary>nearest_alive: the first of the live colors with the smallest distance, in the order of the C code.</summary>
    private int NearestAlive(uint lattice, Vector128<int> v, int self, out int distance)
    {
        int best = -1, bestDistance = int.MaxValue;
        var list = _list.AsSpan(0, _used);
        if (_live is > 0 and <= 1024 && Avx2.IsSupported)
        {
            int slot = self >= 0 && _liveIndex[self] < _live && _liveList[_liveIndex[self]] == self ? _liveIndex[self] : -1;
            return NearestLive(v, slot, out distance);
        }
        if (_live is > 0 and <= 1024)
        {
            foreach (int j in _liveList.AsSpan(0, _live))
            {
                if (j == self) continue;
                int d = Distance(list[j].Value, v);
                if (d < bestDistance) (bestDistance, best) = (d, j);
            }
            distance = best >= 0 ? bestDistance : 0;
            return best;
        }
        int i0 = (int)(lattice & 255), i1 = (int)(lattice >> 8 & 255), i2 = (int)(lattice >> 16 & 255), i3 = (int)(lattice >> 24), dim = _dim;
        for (int r = 1; r < dim; r++)
        {
            if (best >= 0 && (long)r * _gap * r * _gap > bestDistance) break;
            for (int a = Math.Max(i0 - r, 0); a <= Math.Min(i0 + r, dim - 1); a++)
                for (int b = Math.Max(i1 - r, 0); b <= Math.Min(i1 + r, dim - 1); b++)
                {
                    int dab = Math.Max(Math.Abs(a - i0), Math.Abs(b - i1)), at = a * dim + b;
                    if (!_alpha) Line(at, a + b, i2, r, dab == r);
                    else
                        for (int c = Math.Max(i2 - r, 0); c <= Math.Min(i2 + r, dim - 1); c++) Line(at * dim + c, a + b + c, i3, r, Math.Max(dab, Math.Abs(c - i2)) == r);
                }
        }
        distance = best >= 0 ? bestDistance : 0;
        return best;

        // the cells of the last coordinate: all within the radius, or only the two at the border
        void Line(int at, int sum, int center, int r, bool all)
        {
            int step = all ? 1 : 2 * r;
            for (int c = center - r; c <= center + r; c += step)
                if ((uint)c < (uint)_dim && (sum + c & 1) == 0) Check(at * _dim + c);
        }

        void Check(int position)
        {
            int e = _cell[position] - 1;
            if (e < 0 || e == self || !_list[e].Alive) return;
            int d = Distance(_list[e].Value, v);
            if (d < bestDistance) (bestDistance, best) = (d, e);
        }
    }

    /// <summary>The scan of all live colors, eight at a time. The color of <paramref name="skip"/> does not count.</summary>
    private int NearestLive(Vector128<int> v, int skip, out int distance)
    {
        const int far = 10000 * 0x10001;
        int kept = 0;
        if (skip >= 0) (kept, _first[skip]) = (_first[skip], far);
        // what is behind the end can never be the nearest
        int end = _live + 7 & ~7;
        _first.AsSpan(_live, end - _live).Fill(far);
        Vector256<short> rg = Vector256.Create(v.GetElement(0) | v.GetElement(1) << 16).AsInt16(), ba = Vector256.Create(v.GetElement(2) | v.GetElement(3) << 16).AsInt16();
        Vector256<int> best = Vector256.Create(int.MaxValue), at = default, index = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), step = Vector256.Create(8);
        ReadOnlySpan<int> first = _first.AsSpan(0, end), second = _second.AsSpan(0, end);
        for (; first.Length >= 8 && second.Length >= 8; first = first[8..], second = second[8..])
        {
            Vector256<short> a = Vector256.Create(first).AsInt16() - rg, b = Vector256.Create(second).AsInt16() - ba;
            var d = Avx2.MultiplyAddAdjacent(a, a) + Avx2.MultiplyAddAdjacent(b, b);
            var less = Vector256.LessThan(d, best);
            best = Vector256.Min(best, d);
            at = Vector256.ConditionalSelect(less, index, at);
            index += step;
        }
        if (skip >= 0) _first[skip] = kept;
        int least = int.MaxValue, slot = 0;
        for (int i = 0; i < 8; i++)
            if (best[i] < least || best[i] == least && at[i] < slot) (least, slot) = (best[i], at[i]);
        bool found = least < 100_000_000;
        distance = found ? least : 0;
        return found ? _liveList[slot] : -1;
    }

    /// <summary>Puts a color at a place of the live list.</summary>
    private void SetLive(int slot, int i)
    {
        (_liveList[slot], _liveIndex[i]) = (i, slot);
        var v = _list[i].Value;
        (_first[slot], _second[slot]) = (v.GetElement(0) | v.GetElement(1) << 16, v.GetElement(2) | v.GetElement(3) << 16);
    }

    private void SearchNearest(int i)
    {
        ref var e = ref _list[i];
        e.Nearest = NearestAlive(e.Lattice, e.Value, i, out e.Distance);
    }

    private void Push(long impact, int index)
    {
        if (_heapCount == _heap.Length) Array.Resize(ref _heap, 2 * _heapCount);
        int i = _heapCount++;
        for (; i > 0 && _heap[(i - 1) / 2].Impact > impact; i = (i - 1) / 2) _heap[i] = _heap[(i - 1) / 2];
        _heap[i] = (impact, index);
    }

    private (long Impact, int Index) Pop()
    {
        var (top, last) = (_heap[0], _heap[--_heapCount]);
        int i = 0;
        for (int c; (c = 2 * i + 1) < _heapCount; i = c)
        {
            if (c + 1 < _heapCount && _heap[c + 1].Impact < _heap[c].Impact) c++;
            if (_heap[c].Impact >= last.Impact) break;
            _heap[i] = _heap[c];
        }
        _heap[i] = last;
        return top;
    }

    /// <summary>Drops the color with the smallest impact until only <paramref name="target"/> are left.</summary>
    private void Reduce(int target)
    {
        if (_liveList.Length < _used) (_liveList, _liveIndex, _first, _second) = (new int[_list.Length], new int[_list.Length], new int[_list.Length + 8], new int[_list.Length + 8]);
        (_live, _heapCount) = (0, 0);
        for (int i = 0; i < _used; i++)
        {
            if (!_list[i].Alive) continue;
            SetLive(_live++, i);
        }
        for (int k = 0; k < _live; k++)
        {
            int i = _liveList[k];
            SearchNearest(i);
            Push(_list[i].Count * _list[i].Distance, i);
        }
        while (_live > target)
        {
            var (impact, i) = Pop();
            if (!_list[i].Alive) continue;
            if (!_list[_list[i].Nearest].Alive) SearchNearest(i);
            long now = _list[i].Count * _list[i].Distance;
            if (now != impact)
            {
                Push(now, i);
                continue;
            }
            _list[i].Alive = false;
            _list[_list[i].Nearest].Count += _list[i].Count;
            SetLive(_liveIndex[i], _liveList[--_live]);
        }
    }

    private void Touch(int position)
    {
        if (_touchedCount == _touched.Length) Array.Resize(ref _touched, 2 * _touchedCount);
        _touched[_touchedCount++] = position;
    }

    /// <summary>One pass of error diffusion.</summary>
    private interface IPass
    {
        /// <summary>The color that the pixel should get, without the carried error; false: done.</summary>
        static abstract bool Fetch(LatticePalFilter s, ReadOnlySpan<byte> src, int x, int index, Vector128<int> error, Span<byte> dst, out Vector128<int> color);
        /// <summary>Chooses the color of a lattice point for a pixel.</summary>
        static abstract Vector128<int> Pick(LatticePalFilter s, Vector128<int> f, int x, int index, Span<byte> dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> Load(ReadOnlySpan<byte> src, int x)
    {
        var p = src.Slice(x * _step, _step);
        return Vector128.Create(p[_ro], p[_go], p[_bo], _alpha ? _ao >= 0 ? p[_ao] : 255 : 0);
    }

    private readonly struct FirstPass : IPass
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Fetch(LatticePalFilter s, ReadOnlySpan<byte> src, int x, int index, Vector128<int> error, Span<byte> dst, out Vector128<int> color)
        {
            color = s.Load(src, x);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<int> Pick(LatticePalFilter s, Vector128<int> f, int x, int index, Span<byte> dst)
        {
            var v = s.ValueOf(f);
            int p = s.PositionOf(f);
            s.Count(p, f, v);
            s._positions[index] = p;
            return v;
        }
    }

    private int NearestSlot(Vector128<int> v)
    {
        if (Avx2.IsSupported) return _list[Math.Max(NearestLive(v, -1, out _), 0)].Nearest;
        int best = int.MaxValue, slot = 0;
        foreach (int j in _liveList.AsSpan(0, _live))
        {
            int d = Distance(_list[j].Value, v);
            if (d < best) (best, slot) = (d, _list[j].Nearest);
        }
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> PaletteColor(int slot)
    {
        uint c = _palette[slot];
        return Vector128.Create((int)(c >> 16 & 255), (int)(c >> 8 & 255), (int)(c & 255), _alpha ? (int)(c >> 24) : 0);
    }

    /// <summary>refine_full: the cell table holds slot + 1.</summary>
    private readonly struct FullPass : IPass
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Fetch(LatticePalFilter s, ReadOnlySpan<byte> src, int x, int index, Vector128<int> error, Span<byte> dst, out Vector128<int> color) =>
            FirstPass.Fetch(s, src, x, index, error, dst, out color);

        public static Vector128<int> Pick(LatticePalFilter s, Vector128<int> f, int x, int index, Span<byte> dst)
        {
            int p = s.PositionOf(f), slot = s._cell[p] - 1;
            if (slot < 0)
            {
                slot = s.NearestSlot(s.ValueOf(f));
                s.Touch(p);
                s._cell[p] = slot + 1;
            }
            dst[x] = (byte)slot;
            return s.PaletteColor(slot);
        }
    }

    /// <summary>refine_residual: the cell table holds list indices + 1, or -(slot + 1) for cells resolved here.</summary>
    private readonly struct ResidualPass : IPass
    {
        public static bool Fetch(LatticePalFilter s, ReadOnlySpan<byte> src, int x, int index, Vector128<int> error, Span<byte> dst, out Vector128<int> color)
        {
            ref readonly var e = ref s._list[s._cell[s._positions[index]] - 1];
            color = e.Value;
            if (!e.Alive || error != Vector128<int>.Zero) return true;
            dst[x] = (byte)e.Nearest;
            return false;
        }

        public static Vector128<int> Pick(LatticePalFilter s, Vector128<int> f, int x, int index, Span<byte> dst)
        {
            int p = s.PositionOf(f), v = s._cell[p], slot;
            if (v > 0) slot = s._list[v - 1].Nearest;
            else if (v < 0) slot = -v - 1;
            else
            {
                slot = s.NearestSlot(s.ValueOf(f));
                s.Touch(p);
                s._cell[p] = -(slot + 1);
            }
            dst[x] = (byte)slot;
            return s.PaletteColor(slot);
        }
    }

    /// <summary>batch_assign: assigns every pixel to a live color and recounts.</summary>
    private readonly struct BatchPass : IPass
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Fetch(LatticePalFilter s, ReadOnlySpan<byte> src, int x, int index, Vector128<int> error, Span<byte> dst, out Vector128<int> color) =>
            FirstPass.Fetch(s, src, x, index, error, dst, out color);

        public static Vector128<int> Pick(LatticePalFilter s, Vector128<int> f, int x, int index, Span<byte> dst)
        {
            int p = s.PositionOf(f), v = s._cell[p], j = Math.Abs(v) - 1;
            if (v == 0 || !s._list[j].Alive)
            {
                j = s.NearestAlive(Pack(f), s.ValueOf(f), -1, out _);
                if (v == 0) s.Touch(p);
                s._cell[p] = -(j + 1);
            }
            s._list[j].Count++;
            s._positions[index] = j;
            return s._list[j].Value;
        }
    }

    private void Diffuse<T>(Frame f, Frame? o) where T : struct, IPass
    {
        int w = In.Width;
        Array.Clear(_errors[0]);
        Array.Clear(_errors[1]);
        for (int y = 0; y < In.Height; y++)
        {
            var src = f.Row(0, y, w * _step);
            var dst = o is null ? default : o.Row(0, y, w);
            int dir = (y & 1) != 0 ? -1 : 1;
            Span<Vector128<int>> cur = _errors[y & 1].AsSpan(0, w + 2), next = _errors[y + 1 & 1].AsSpan(0, w + 2);
            next.Clear();
            var ahead = Vector128<int>.Zero; // the error for the next pixel of this row
            for (int k = 0; k < w; k++)
            {
                int x = dir > 0 ? k : w - 1 - k;
                var e = cur[x + 1] + ahead;
                ahead = Vector128<int>.Zero;
                if (!T.Fetch(this, src, x, y * w + x, e, dst, out var c)) continue;
                var px = Vector128.Min(Vector128.Max(c + (e + Vector128.Create(8) >> 4), Vector128<int>.Zero), Vector128.Create(255));
                var q = px - T.Pick(this, Quantize(px), x, y * w + x, dst);
                var q4 = q << 2;
                ahead = (q << 3) - q;
                next[x - dir + 1] += q4 - q;
                next[x + 1] += q4 + q;
                next[x + dir + 1] += q;
            }
        }
    }

    private void Ordered(Frame f)
    {
        int w = In.Width, bits = _dither == BlueNoise ? BlueShift : 3, mask = (1 << bits) - 1;
        Vector128<byte> order = _order;
        var weights = _weights;
        for (int y = 0; y < In.Height; y++)
        {
            var src = f.Row(0, y, w * _step);
            var row = _dither == 0 ? default : _pattern.AsSpan((y & mask) << bits, mask + 1);
            var positions = _positions.AsSpan(y * w, w);
            for (int x = OrderedEights(src, positions, y & mask, mask); x < positions.Length; x++)
            {
                // the last pixels of three bytes have no fourth one to read
                int at = x * _step;
                var c = _fourth && at + 4 <= src.Length ? Vector128.Shuffle(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(at, 4))).AsByte(), order).AsInt32() : Load(src, x);
                if (!row.IsEmpty) c += row[x & mask];
                var q = Quantize(c);
                int p = Vector128.Sum(q * weights), i = _cell[p];
                positions[x] = p;
                if (i == 0) i = AddColor(p, q, ValueOf(q));
                _list[i - 1].Count++;
            }
        }
    }

    /// <summary>The same for eight pixels at a time, without branches; returns the number of pixels done.</summary>
    private int OrderedEights(ReadOnlySpan<byte> src, Span<int> positions, int line, int mask)
    {
        // every pixel becomes the low bytes of an integer
        Vector128<byte> spread = _step == 3 ? Vector128.Create((byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80) : Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        int half = 4 * _step, sr = 8 * _ro, sg = 8 * _go, sb = 8 * _bo, sa = 8 * Math.Max(_ao, 0), dim = _dim, x = 0;
        bool alpha = _alpha, dither = _dither != 0;
        var low = Vector256.Create(255);
        var opaque = _ao >= 0 ? Vector256<int>.Zero : low;
        ReadOnlySpan<int> planes = dither ? _planes.AsSpan(4 * line * (mask + 1), 4 * (mask + 1)) : default;
        for (; x + 8 <= positions.Length && src.Length >= half + 16; x += 8, src = src[(2 * half)..])
        {
            var c = Vector256.Create(Vector128.Shuffle(Vector128.Create(src[..16]), spread), Vector128.Shuffle(Vector128.Create(src.Slice(half, 16)), spread)).AsInt32();
            Vector256<int> r = c >> sr & low, g = c >> sg & low, b = c >> sb & low, a = c >> sa & low | opaque;
            if (dither)
            {
                int at = 4 * (x & mask);
                r += Vector256.Create(planes.Slice(at, 8));
                g += Vector256.Create(planes.Slice(at + 8, 8));
                b += Vector256.Create(planes.Slice(at + 16, 8));
                a += Vector256.Create(planes.Slice(at + 24, 8));
            }
            r = Near(r, out var dr);
            g = Near(g, out var dg);
            b = Near(b, out var db);
            Vector256<float> da = default;
            var sum = r + g + b;
            if (alpha)
            {
                a = Near(a, out da);
                sum += a;
            }
            else a = default;
            // where the sum is odd, the coordinate with the largest error (the first of them) goes the other way
            var move = Vector256.Equals(sum & Vector256<int>.One, Vector256<int>.One);
            Vector256<float> ar = Vector256.Abs(dr), ag = Vector256.Abs(dg), ab = Vector256.Abs(db), aa = Vector256.Abs(da);
            Vector256<int> ig = Vector256.GreaterThan(ag, ar).AsInt32(), ib = Vector256.GreaterThan(ab, Vector256.Max(ar, ag)).AsInt32(), ia = Vector256.GreaterThan(aa, Vector256.Max(Vector256.Max(ar, ag), ab)).AsInt32();
            r = Move(r, dr, Vector256.AndNot(move, ig | ib | ia));
            g = Move(g, dg, Vector256.AndNot(move & ig, ib | ia));
            b = Move(b, db, Vector256.AndNot(move & ib, ia));
            if (alpha) a = Move(a, da, move & ia);
            var p = (r * dim + g) * dim + b;
            if (alpha) p = p * dim + a;
            var to = positions.Slice(x, 8);
            p.CopyTo(to);
            for (int k = 0; k < to.Length; k++)
            {
                int i = _cell[to[k]];
                if (i == 0)
                {
                    var q = Vector128.Create(r[k], g[k], b[k], a[k]);
                    i = AddColor(to[k], q, ValueOf(q));
                }
                _list[i - 1].Count++;
            }
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<int> Near(Vector256<int> v, out Vector256<float> error)
    {
        var u = Vector256.Min(Vector256.Max(Vector256.ConvertToSingle(v) * _scale.ToScalar(), Vector256<float>.Zero), Vector256.Create(_limit.ToScalar()));
        var r = Vector256.Round(u);
        error = u - r;
        return Vector256.ConvertToInt32(r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<int> Move(Vector256<int> v, Vector256<float> error, Vector256<int> where)
    {
        var one = Vector256<int>.One;
        var dir = Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(error, Vector256<float>.Zero).AsInt32(), one, -one);
        var to = v + dir;
        var outside = Vector256.LessThan(to, Vector256<int>.Zero) | Vector256.GreaterThan(to, Vector256.Create(_density));
        return v + (Vector256.ConditionalSelect(outside, -dir, dir) & where);
    }

    /// <summary>The pattern once more, by component: eight values of each in turn.</summary>
    private void SplitPattern()
    {
        _planes = new int[4 * _pattern.Length];
        for (int i = 0; i < _pattern.Length; i++)
            for (int k = 0; k < 4; k++) _planes[(i >> 3) * 32 + 8 * k + (i & 7)] = _pattern[i].GetElement(k);
    }

    private void ReduceBatched(Frame f)
    {
        int alive = _used;
        while (alive > _max)
        {
            alive = _max + (alive - _max) / 2;
            Reduce(alive);
            foreach (int j in _liveList.AsSpan(0, _live)) _list[j].Count = 0;
            Diffuse<BatchPass>(f, null);
            for (int k = 0; k < _live;)
            {
                int i = _liveList[k];
                if (_list[i].Count != 0)
                {
                    k++;
                    continue;
                }
                _list[i].Alive = false;
                SetLive(k, _liveList[--_live]);
                alive--;
            }
        }
    }

    private uint ColorOf(in Entry e) => (_alpha ? (uint)e.Value.GetElement(3) << 24 : 0xff000000) | (uint)(e.Value.ToScalar() << 16 | e.Value.GetElement(1) << 8 | e.Value.GetElement(2));

    /// <summary>Gives every live color a palette slot (in Nearest), if possible one with the same or a similar color in the previous frame.</summary>
    private void AssignSlots()
    {
        Span<bool> claimed = stackalloc bool[256];
        claimed.Clear();
        for (int i = 0; i < _used; i++)
        {
            ref var e = ref _list[i];
            if (!e.Alive) continue;
            e.Nearest = -1;
            uint c = ColorOf(e);
            for (int slot = 0; slot < 256; slot++)
                if (_previous[slot] == c && !claimed[slot])
                {
                    claimed[slot] = true;
                    e.Nearest = slot;
                    break;
                }
        }
        _previous.CopyTo(_palette, 0);
        for (int i = 0; i < _used; i++)
        {
            ref var e = ref _list[i];
            if (!e.Alive) continue;
            uint c = ColorOf(e);
            if (e.Nearest < 0)
            {
                int best = int.MaxValue;
                for (int slot = 0; slot < 256; slot++)
                {
                    if (claimed[slot]) continue;
                    uint p = _previous[slot];
                    int da = (int)(p >> 24) - (int)(c >> 24), dr = (int)(p >> 16 & 255) - (int)(c >> 16 & 255), dg = (int)(p >> 8 & 255) - (int)(c >> 8 & 255), db = (int)(p & 255) - (int)(c & 255);
                    int d = da * da + dr * dr + dg * dg + db * db;
                    if (d < best) (best, e.Nearest) = (d, slot);
                }
                claimed[e.Nearest] = true;
            }
            _palette[e.Nearest] = c;
        }
        _palette.CopyTo(_previous, 0);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height;
        var o = NewLike(f);
        (_used, _live) = (0, 0);
        if (_dither == FloydSteinberg) Diffuse<FirstPass>(f, null);
        else Ordered(f);
        bool reduced = _used > _max;
        if (reduced)
        {
            if (_refine == Batched) ReduceBatched(f);
            else Reduce(_max);
        }
        AssignSlots();
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(o.Row(1, 0, 1024)[(4 * i)..], _palette[i]);
        if (reduced && _refine == Batched)
        {
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(0, y, w);
                var s = _positions.AsSpan(y * w, w);
                for (int x = 0; x < d.Length; x++) d[x] = (byte)_list[s[x]].Nearest;
            }
        }
        else
        {
            for (int i = 0; i < _used; i++)
            {
                if (_list[i].Alive) continue;
                SearchNearest(i);
                _list[i].Nearest = _list[_list[i].Nearest].Nearest;
            }
            if (reduced && _refine == Residual) Diffuse<ResidualPass>(f, o);
            else
            {
                bool full = reduced && _refine == Full;
                for (int i = 0; i < _used; i++) _cell[_list[i].Position] = _list[i].Nearest + (full ? 1 : 0);
                if (full) Diffuse<FullPass>(f, o);
                else
                    for (int y = 0; y < h; y++)
                    {
                        var d = o.Row(0, y, w);
                        var s = _positions.AsSpan(y * w, w);
                        for (int x = 0; x < d.Length; x++) d[x] = (byte)_cell[s[x]];
                    }
            }
        }
        for (int i = 0; i < _used; i++) _cell[_list[i].Position] = 0;
        foreach (int p in _touched.AsSpan(0, _touchedCount)) _cell[p] = 0;
        _touchedCount = 0;
        Graph.Recycle(f);
        Send(0, o);
    }
}
